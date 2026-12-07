// Copyright © Logship LLC. All rights reserved.
using Logship.Agent.DeviceIdentifier.Formatter;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Logship.Agent.FileBasedTests.Security;

[TestClass]
public sealed class DeviceIdentifierFormatTests
{
    [TestMethod]
    public void TheDeviceIdentifier_IsAStable512BitHashOnEveryPlatform()
    {
        var formatter = new Sha512Formatter();
        var first = formatter.Format(new Dictionary<string, string> { ["host"] = "a", ["os"] = "b" });
        var reordered = formatter.Format(new Dictionary<string, string> { ["os"] = "b", ["host"] = "a" });

        Assert.AreEqual(128, first.Length);
        Assert.AreEqual(first, reordered);
    }
}
