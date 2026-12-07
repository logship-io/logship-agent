// Copyright © Logship LLC. All rights reserved.
using Logship.Agent.Core.Configuration;
using Logship.Agent.Core.Events;
using Logship.Agent.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;

namespace Logship.Agent.FileBasedTests.Security;

[TestClass]
public sealed class RejectedCredentialTests
{
    private static string Jwt(DateTime expires, Guid? account = null) =>
        new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            claims: account is { } id ? [new Claim("AccountId", id.ToString())] : [], notBefore: expires.AddDays(-1), expires: expires));

    [TestMethod]
    public async Task ARejectedExpiredSavedCredential_IsDiscardedAndTheAgentEnrollsAgain()
    {
        var backend = new Backend(Jwt(DateTime.UtcNow.AddDays(-1)));
        using var authenticator = backend.CreateAuthenticator(registrationToken: null);
        await authenticator.SetTokens(backend.Saved, null, CancellationToken.None);

        var (refresh, access) = await authenticator.RefreshAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.AreEqual(1, backend.Deletes);
        Assert.AreEqual(backend.Issued, refresh);
        Assert.AreEqual(backend.Issued, access);
        Assert.AreEqual(backend.Issued, backend.Saved);
    }

    [TestMethod]
    public async Task ARejectedExpiredSavedCredential_FallsBackToTheConfiguredRegistrationToken()
    {
        var backend = new Backend(Jwt(DateTime.UtcNow.AddDays(-1)));
        var configured = Jwt(DateTime.UtcNow.AddDays(2));
        backend.Accepted = configured;
        using var authenticator = backend.CreateAuthenticator(configured);
        await authenticator.SetTokens(backend.Saved, null, CancellationToken.None);

        await authenticator.RefreshAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.AreEqual(1, backend.Deletes);
        Assert.AreEqual(0, backend.Enrollments, "The configured token is used before enrolling without one.");
    }

    [TestMethod]
    public async Task ARejectedUnexpiredSavedCredential_IsKept()
    {
        var backend = new Backend(Jwt(DateTime.UtcNow.AddDays(1)));
        using var authenticator = backend.CreateAuthenticator(registrationToken: null);
        await authenticator.SetTokens(backend.Saved, null, CancellationToken.None);
        using var stop = new CancellationTokenSource();

        var refresh = authenticator.RefreshAsync(stop.Token);
        await backend.Rejected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await stop.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => refresh);

        Assert.AreEqual(0, backend.Deletes);
        Assert.AreEqual(0, backend.Enrollments);
    }

    [TestMethod]
    public async Task AForbiddenSavedCredentialOfAnotherAccount_IsDiscardedAndTheAgentEnrollsAgain()
    {
        var backend = new Backend(Jwt(DateTime.UtcNow.AddDays(1), Guid.NewGuid())) { Refusal = HttpStatusCode.Forbidden };
        using var authenticator = backend.CreateAuthenticator(registrationToken: null);
        await authenticator.SetTokens(backend.Saved, null, CancellationToken.None);

        var (refresh, _) = await authenticator.RefreshAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.AreEqual(1, backend.Deletes);
        Assert.AreEqual(1, backend.Enrollments);
        Assert.AreEqual(backend.Issued, refresh);
    }

    [TestMethod]
    public async Task AForbiddenSavedCredentialOfTheConfiguredAccount_IsKept()
    {
        var backend = new Backend(Jwt(DateTime.UtcNow.AddDays(1))) { Refusal = HttpStatusCode.Forbidden };
        using var authenticator = backend.CreateAuthenticator(registrationToken: null, saved => Jwt(DateTime.UtcNow.AddDays(1), saved));
        await authenticator.SetTokens(backend.Saved, null, CancellationToken.None);
        using var stop = new CancellationTokenSource();

        var refresh = authenticator.RefreshAsync(stop.Token);
        await backend.Rejected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await stop.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => refresh);

        Assert.AreEqual(0, backend.Deletes);
        Assert.AreEqual(0, backend.Enrollments);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized)]
    [DataRow(HttpStatusCode.Forbidden)]
    public async Task ARefusalCarryingARefreshToken_IsAPendingAgentThatKeepsTheRenewedCredential(HttpStatusCode refusal)
    {
        var pending = Jwt(DateTime.UtcNow.AddMinutes(5));
        var backend = new Backend(Jwt(DateTime.UtcNow.AddMinutes(1))) { Refusal = refusal, Pending = pending };
        using var authenticator = backend.CreateAuthenticator(registrationToken: null);
        await authenticator.SetTokens(backend.Saved, null, CancellationToken.None);
        using var stop = new CancellationTokenSource();

        var refresh = authenticator.RefreshAsync(stop.Token);
        await backend.Stored.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await stop.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => refresh);

        Assert.AreEqual(pending, backend.Saved);
        Assert.AreEqual(0, backend.Deletes);
    }

    private sealed class Backend(string saved) : HttpMessageHandler, IHttpClientFactory, ITokenStorage
    {
        public string? Saved { get; private set; } = saved;
        public string Issued { get; } = Jwt(DateTime.UtcNow.AddDays(1));
        public string? Accepted { get; set; }
        public HttpStatusCode Refusal { get; init; } = HttpStatusCode.Unauthorized;
        public string? Pending { get; init; }
        public TaskCompletionSource Stored { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Deletes { get; private set; }
        public int Enrollments { get; private set; }
        public TaskCompletionSource Rejected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public OutputAuthenticator CreateAuthenticator(string? registrationToken, Func<Guid, string>? savedForAccount = null)
        {
            var account = Guid.NewGuid();
            this.Saved = savedForAccount?.Invoke(account) ?? this.Saved;
            return new(
                Options.Create(new OutputConfiguration
                {
                    Endpoint = "http://backend.test",
                    Account = account,
                    Registration = registrationToken is null ? null : new RegistrationConfiguration { RegistrationToken = registrationToken },
                }),
                this,
                this,
                NullLogger<OutputAuthenticator>.Instance);
        }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var bearer = request.Headers.Authorization?.Parameter;
            if (bearer is null)
            {
                this.Enrollments++;
            }
            else if (bearer != this.Accepted)
            {
                this.Rejected.TrySetResult();
                return Task.FromResult(new HttpResponseMessage(this.Refusal)
                {
                    RequestMessage = request,
                    Content = new StringContent(this.Pending is null ? string.Empty : $$"""{"refreshToken":"{{this.Pending}}","accessToken":""}"""),
                });
            }

            var body = $$"""{"refreshToken":"{{this.Issued}}","accessToken":"{{this.Issued}}","expiresUtc":"2099-01-01T00:00:00Z"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(body) });
        }

        public Task<string> GetEnrollmentProofAsync(Guid accountId, CancellationToken cancellationToken) => Task.FromResult("proof");

        public Task StoreTokenAsync(string token, CancellationToken cancellationToken)
        {
            this.Saved = token;
            this.Stored.TrySetResult();
            return Task.CompletedTask;
        }

        public Task DeleteTokenAsync(CancellationToken cancellationToken)
        {
            this.Deletes++;
            this.Saved = null;
            return Task.CompletedTask;
        }

        public Task<string?> RetrieveTokenAsync(CancellationToken cancellationToken) => Task.FromResult(this.Saved);
    }
}
