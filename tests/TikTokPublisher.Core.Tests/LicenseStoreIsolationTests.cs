using FluentAssertions;
using PublisherShared.Licensing;
using System.Security.Cryptography;
using System.Text;

namespace TikTokPublisher.Core.Tests;

[Collection("Account AI data root")]
public sealed class LicenseStoreIsolationTests : IDisposable
{
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    public LicenseStoreIsolationTests() => LicenseStore.MacTestKey.Value = _ => _key.ToArray();

    public void Dispose()
    {
        LicenseStore.MacTestKey.Value = null;
        CryptographicOperations.ZeroMemory(_key);
    }

    [Fact]
    public void Mac_migration_preserves_the_original_on_key_failure_and_rejects_tampering()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var previous = LicenseStore.StateDirectory;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            LicenseStore.UseStateDirectory(directory.FullName);
            const string legacy = "TUC-ACCOUNT-STATE-V1\n{\"token\":\"sample-token\",\"refresh_token\":\"sample-refresh\"}";
            File.WriteAllText(LicenseStore.StatePath, legacy);
            LicenseStore.MacTestKey.Value = _ => throw new CryptographicException("locked");
            LicenseStore.MigrateMacStateOnStartup();
            Assert.Equal("sample-token", LicenseStore.Load().Token);
            Assert.Throws<CryptographicException>(() => LicenseStore.Save(new LicenseState { Token = "replacement" }));
            Assert.Equal(legacy, File.ReadAllText(LicenseStore.StatePath));
            LicenseStore.MacTestKey.Value = _ => _key.ToArray();
            Assert.Equal("sample-refresh", LicenseStore.Load().RefreshToken);
            Assert.Equal(legacy, File.ReadAllText(LicenseStore.StatePath));
            LicenseStore.MigrateMacStateOnStartup();
            var encrypted = File.ReadAllBytes(LicenseStore.StatePath);
            Assert.DoesNotContain("sample-", Encoding.UTF8.GetString(encrypted));
            Assert.Equal("sample-token", LicenseStore.Load().Token);
            LicenseStore.MigrateMacStateOnStartup();
            Assert.Equal(encrypted, File.ReadAllBytes(LicenseStore.StatePath));
            encrypted[^1] ^= 1;
            File.WriteAllBytes(LicenseStore.StatePath, encrypted);
            Assert.Empty(LicenseStore.Load().Token);
            Assert.Equal(encrypted, File.ReadAllBytes(LicenseStore.StatePath));
        }
        finally
        {
            LicenseStore.UseStateDirectory(previous);
            directory.Delete(true);
        }
    }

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
