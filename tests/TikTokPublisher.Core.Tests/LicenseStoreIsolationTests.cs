using FluentAssertions;
using PublisherShared.Licensing;

namespace TikTokPublisher.Core.Tests;

public sealed class LicenseStoreIsolationTests
{
    [Fact]
    public void VerificationFromPreviousLoginCannotReplaceOrClearCurrentLogin()
    {
        var previous = LicenseStore.StateDirectory;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            LicenseStore.UseStateDirectory(directory.FullName);
            var xinge = new LicenseState
            {
                ServerUrl = "https://xinge.example", AccountUsername = "user", MachineId = "device", Token = "first",
                ServerKind = "xinge", XingeRemoteDispatch = true,
            };
            var renewed = new LicenseState
            {
                ServerUrl = xinge.ServerUrl, AccountUsername = xinge.AccountUsername, MachineId = xinge.MachineId, Token = "renewed",
                ServerKind = "xinge", XingeRemoteDispatch = true,
            };
            LicenseStore.Save(xinge);
            LicenseStore.TryApplyVerification(xinge, renewed).Should().BeTrue();
            LicenseStore.Load().Token.Should().Be("renewed");

            LicenseStore.Save(new LicenseState
            {
                ServerUrl = "https://other.example", AccountUsername = "user", MachineId = "device", Token = "other",
            });
            LicenseStore.TryApplyVerification(xinge, renewed).Should().BeFalse();
            LicenseStore.TryApplyVerification(xinge, updated: null).Should().BeFalse();
            LicenseStore.Load().ServerUrl.Should().Be("https://other.example");

            LicenseStore.Clear();
            LicenseStore.TryApplyVerification(renewed, xinge).Should().BeFalse();
            LicenseStore.Load().IsActivated().Should().BeFalse();
        }
        finally
        {
            LicenseStore.UseStateDirectory(previous.EndsWith(".tiktok_publisher", StringComparison.OrdinalIgnoreCase)
                ? null
                : previous);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void UseStateDirectory_KeepsLoginStateOutOfTheMainAppFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"registration-pdf-license-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var previous = LicenseStore.StateDirectory;
        try
        {
            LicenseStore.UseStateDirectory(directory);
            LicenseStore.Save(new LicenseState
            {
                LicenseKey = "registration-pdf-only",
                AccountUsername = "pdf-user",
                MachineId = "machine",
                Token = "token",
                BoundLicenseKey = "PDF-CODE",
                BoundLicenseToken = "code-token",
            });

            File.Exists(Path.Combine(directory, "license_state.bin")).Should().BeTrue();
            var loaded = LicenseStore.Load();
            loaded.AccountUsername.Should().Be("pdf-user");
            loaded.BoundLicenseKey.Should().Be("PDF-CODE");
            loaded.BoundLicenseToken.Should().Be("code-token");
        }
        finally
        {
            LicenseStore.UseStateDirectory(previous.EndsWith(".tiktok_publisher", StringComparison.OrdinalIgnoreCase)
                ? null
                : previous);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }
}
