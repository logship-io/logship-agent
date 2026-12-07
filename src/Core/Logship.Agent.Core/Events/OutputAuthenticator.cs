// <copyright file="OutputAuthenticator.cs" company="Logship LLC">
// Copyright (c) Logship LLC. All rights reserved.
// </copyright>

using Logship.Agent.Core.Configuration;
using Logship.Agent.Core.Internals;
using Logship.Agent.Core.Internals.Models;
using Logship.Agent.Core.Services;
using Logship.Agent.DeviceIdentifier.Formatter;
using Logship.DeviceIdentifier;
using Logship.DeviceIdentifier.Components;
using Logship.DeviceIdentifier.Components.Linux;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;

namespace Logship.Agent.Core.Events
{
    public sealed class OutputAuthenticator : IOutputAuth, IRefreshAuth, IDisposable
    {
        private readonly string endpoint;
        private readonly string? configuredCredential;
        private readonly Guid accountId;
        private readonly ITokenStorage tokenStorage;
        private readonly IHttpClientFactory httpClient;
        private readonly ILogger<OutputAuthenticator> logger;
        private readonly SemaphoreSlim semaphore = new SemaphoreSlim(1);
        private string? deviceId;

        private string? accessToken;
        private DateTime? refreshAt;
        private string? refreshToken;
        private bool approvalAnnounced;

        public OutputAuthenticator(IOptions<OutputConfiguration> config, ITokenStorage tokenStorage, IHttpClientFactory httpClient, ILogger<OutputAuthenticator> logger)
        {
            this.endpoint = config.Value.Endpoint;
            this.accountId = config.Value.Account;
            this.configuredCredential = config.Value.Registration?.RegistrationToken;
            this.tokenStorage = tokenStorage;
            this.httpClient = httpClient;
            this.logger = logger;

            this.deviceId = null;
        }

        public async ValueTask<bool> TryAddAuthAsync(HttpRequestMessage requestMessage, CancellationToken token)
        {
            if (this.RequiresRefresh)
            {
                await this.RefreshAsync(token);
                if (string.IsNullOrEmpty(accessToken))
                {
                    AuthenticatorLog.NoAccessToken(logger);
                    return false;
                }
            }

            requestMessage.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            return true;
        }

        private bool RequiresRefresh => string.IsNullOrEmpty(accessToken)
                || string.IsNullOrEmpty(refreshToken)
                || refreshAt == null
                || refreshAt < DateTime.UtcNow;

        public async Task<(string? refreshToken, string? accessToken)> RefreshAsync(CancellationToken token)
        {
            if (this.deviceId == null)
            {
                var deviceHash = new DeviceIdentifierBuilder();
                await deviceHash.AddAspectsAsync(
                [
                    new MacAddressAspect(),
                    new HostNameAspect(),
                    new OperatingSystemAspect(),
                    new DockerContainerIdAspect(),
                ], token);
                this.deviceId = deviceHash.Build(new Sha512Formatter());
            }

            // Add the new log message here
            AuthenticatorLog.DeviceVerificationId(logger, this.deviceId);
            if (this.RequiresRefresh)
            {
                await this.semaphore.WaitAsync(token);
                try
                {
                    if (this.RequiresRefresh)
                    {

                        AuthenticatorLog.AccessToken(logger);

                        // Create refresh model with machine information
                        var model = new AgentRefreshRequestModel(
                            Environment.MachineName,
                            Environment.GetEnvironmentVariable("HOSTNAME") ?? Environment.MachineName,
                            deviceId,
                            [
                                new KeyValuePair<string, string>("os", System.Runtime.InteropServices.RuntimeInformation.OSDescription),
                                new KeyValuePair<string, string>("os_version", System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString()),
                            ]);

                        AgentRefreshResponseModel? content = null;
                        using var client = this.httpClient.CreateClient(nameof(OutputAuthenticator));

                        while (token.IsCancellationRequested == false)
                        {
                            using var request = await Api.PostAgentRefreshAsync(endpoint, this.accountId, model, token);
                            request.Headers.Add("x-ls-agent-deviceid", this.deviceId);

                            if (this.refreshToken != null)
                            {
                                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", this.refreshToken);
                            }
                            else
                            {
                                request.Headers.Add("X-Logship-Enrollment-Proof", await this.tokenStorage.GetEnrollmentProofAsync(this.accountId, token));
                            }

                            try
                            {
                                using var result = await client.SendAsync(request, token);
                                // The backend refuses with 401, or 403 when the credential authenticated. A refusal carrying
                                // a refresh token is an agent that is registered and waiting for approval.
                                if (!result.IsSuccessStatusCode)
                                {
                                    if (result.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                                    {
                                        var responseBody = await result.Content.ReadAsStringAsync(token);

                                        // Try to extract a refresh token from the refusal's response body
                                        if (false == string.IsNullOrWhiteSpace(responseBody))
                                        {
                                            var unauthorizedContent = System.Text.Json.JsonSerializer.Deserialize(responseBody, ModelSourceGenerationContext.Default.AgentRefreshResponseModel);
                                            if (unauthorizedContent != null && !string.IsNullOrEmpty(unauthorizedContent.RefreshToken))
                                            {
                                                AuthenticatorLog.RefreshingWithNewToken(logger);
                                                await this.tokenStorage.StoreTokenAsync(unauthorizedContent.RefreshToken, token);
                                                this.refreshToken = unauthorizedContent.RefreshToken;
                                                this.accessToken = null;
                                                if (false == this.approvalAnnounced)
                                                {
                                                    this.approvalAnnounced = true;
                                                    AuthenticatorLog.AwaitingApproval(logger, this.accountId, this.deviceId);
                                                }

                                                await Task.Delay(15_000, token);
                                                continue;
                                            }
                                        }

                                        // A still-valid configured token can renew the same pre-approved
                                        // agent after a long offline period. The server validates the token.
                                        if (this.configuredCredential != this.refreshToken && SameAgent(this.configuredCredential, this.refreshToken))
                                        {
                                            this.refreshToken = this.configuredCredential;
                                            continue;
                                        }

                                        if (await this.TryDiscardSavedCredentialAsync(token))
                                        {
                                            continue;
                                        }

                                        AuthenticatorLog.CredentialRejected(logger);
                                        this.accessToken = null;
                                        await Task.Delay(15_000, token);
                                        continue;
                                    }

                                    result.EnsureSuccessStatusCode(); // Will throw for other errors
                                }

                                var successBody = await result.Content.ReadAsStringAsync(token);
                                if (string.IsNullOrWhiteSpace(successBody))
                                {
                                    throw new InvalidOperationException("Server returned success with empty body.");
                                }

                                content = System.Text.Json.JsonSerializer.Deserialize(successBody, ModelSourceGenerationContext.Default.AgentRefreshResponseModel);
                                ArgumentNullException.ThrowIfNull(content, nameof(content));
                            }
                            catch (OperationCanceledException) when (token.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                AuthenticatorLog.AccessTokenError(logger, ex);
                            }

                            if (content != null)
                            {
                                break;
                            }

                            await Task.Delay(15_000, token);
                        }

                        token.ThrowIfCancellationRequested();
                        this.accessToken = content!.AccessToken;
                        this.refreshToken = content.RefreshToken;
                        await this.tokenStorage.StoreTokenAsync(this.refreshToken, token);
                        if (false == string.IsNullOrEmpty(this.accessToken))
                        {
                            var handler = new JwtSecurityTokenHandler();
                            var jwtSecurityToken = handler.ReadJwtToken(this.accessToken);

                            var now = DateTime.UtcNow;
                            this.refreshAt = now + ((jwtSecurityToken.ValidTo - now).Duration() / 2);
                        }
                        else
                        {
                            this.refreshAt = null;
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    AuthenticatorLog.AccessTokenError(logger, ex);
                    this.accessToken = null;
                    throw;
                }
                finally
                {
                    this.semaphore.Release();
                }
            }

            return (this.refreshToken, this.accessToken);
        }

        private bool SameAgent(string? configured, string? saved)
        {
            var handler = new JwtSecurityTokenHandler();
            if (configured is null || saved is null || !handler.CanReadToken(configured) || !handler.CanReadToken(saved)) return false;
            var candidate = handler.ReadJwtToken(configured);
            var previous = handler.ReadJwtToken(saved);
            if (candidate.ValidTo <= DateTime.UtcNow) return false;
            string? Claim(JwtSecurityToken jwt, string name) => jwt.Claims.FirstOrDefault(c => c.Type == name)?.Value;
            return Guid.TryParse(Claim(candidate, "AccountId"), out var account) && account == this.accountId
                && Guid.TryParse(Claim(previous, "AccountId"), out var previousAccount) && previousAccount == account
                && Guid.TryParse(Claim(candidate, "AgentId"), out var agent)
                && Guid.TryParse(Claim(previous, "AgentId"), out var previousAgent) && previousAgent == agent;
        }

        private async Task<bool> TryDiscardSavedCredentialAsync(CancellationToken token)
        {
            var handler = new JwtSecurityTokenHandler();
            if (this.refreshToken is null || this.refreshToken == this.configuredCredential || !handler.CanReadToken(this.refreshToken))
            {
                return false;
            }

            var saved = handler.ReadJwtToken(this.refreshToken);
            if (saved.ValidTo != DateTime.MinValue && saved.ValidTo <= DateTime.UtcNow)
            {
                AuthenticatorLog.ExpiredCredentialDiscarded(logger);
            }
            else if (Guid.TryParse(saved.Claims.FirstOrDefault(c => c.Type == "AccountId")?.Value, out var account) && account != this.accountId)
            {
                AuthenticatorLog.OtherAccountCredentialDiscarded(logger, account, this.accountId);
            }
            else
            {
                return false;
            }

            await this.tokenStorage.DeleteTokenAsync(token);
            this.refreshToken = string.IsNullOrWhiteSpace(this.configuredCredential) ? null : this.configuredCredential;
            this.accessToken = null;
            return true;
        }

        public async Task Invalidate(CancellationToken token)
        {
            try
            {
                if (false == this.semaphore.Wait(0, token))
                {
                    await this.semaphore.WaitAsync(token);
                }

                this.accessToken = null;
            }
            finally { this.semaphore.Release(); }
        }

        public void Dispose()
        {
            ((IDisposable)semaphore).Dispose();
        }

        public ValueTask InvalidateAsync(CancellationToken token)
        {
            this.accessToken = null;
            return ValueTask.CompletedTask;
        }

        public async Task SetTokens(string? refreshToken, string? accessToken, CancellationToken token)
        {
            await this.semaphore.WaitAsync(token);
            try
            {
                this.refreshToken = refreshToken;
                this.accessToken = accessToken;
            }
            finally { this.semaphore.Release(); }
        }

        public Task<(string? refreshToken, string? accessToken)> GetTokensAsync(CancellationToken token)
        {
            return Task.FromResult((this.refreshToken, this.accessToken));
        }
    }

    internal sealed partial class AuthenticatorLog
    {
        [LoggerMessage(LogLevel.Error, "Failed to get access token.")]
        public static partial void AccessTokenError(ILogger logger, Exception ex);

        [LoggerMessage(LogLevel.Information, "Refreshing access token.")]
        public static partial void AccessToken(ILogger logger);

        [LoggerMessage(LogLevel.Warning, "No access token resolved. Agent requires permissions for upload.")]
        public static partial void NoAccessToken(ILogger logger);

        [LoggerMessage(LogLevel.Warning, "Registered with account {accountId} and waiting for approval. Device verification ID: {deviceId}")]
        public static partial void AwaitingApproval(ILogger logger, Guid accountId, string deviceId);

        [LoggerMessage(LogLevel.Information, "Received new refresh token. Attempting to refresh with it.")]
        public static partial void RefreshingWithNewToken(ILogger logger);

        [LoggerMessage(LogLevel.Warning, "Agent credential rejected; retrying. If the agent was revoked or deleted, stop it, delete the refresh-token file in Output.dataPath, and start it to enroll again.")]
        public static partial void CredentialRejected(ILogger logger);

        [LoggerMessage(LogLevel.Warning, "The saved agent credential expired and was rejected. Discarding it and enrolling again.")]
        public static partial void ExpiredCredentialDiscarded(ILogger logger);

        [LoggerMessage(LogLevel.Warning, "The saved agent credential belongs to account {savedAccount}, not the configured account {configuredAccount}, and was rejected. Discarding it and enrolling again.")]
        public static partial void OtherAccountCredentialDiscarded(ILogger logger, Guid savedAccount, Guid configuredAccount);

        [LoggerMessage(LogLevel.Information, "Device verification ID: {deviceId}")]
        public static partial void DeviceVerificationId(ILogger logger, string deviceId);
    }
}

