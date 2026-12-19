using System.Runtime.Versioning;
using IcarusStarlink.Core.Secrets;
using IcarusStarlink.Storage.Secrets;

namespace IcarusStarlink.Storage.Tests.Secrets;

/// <summary>
/// Regression (GitHub issue): on a PC where Credential Manager refuses every write (Win32 error
/// 1312), the Nexus key Nexus had accepted couldn't be kept at all. The fallback keeps it in a
/// DPAPI-encrypted file instead. The file store runs against the real DPAPI, like
/// WindowsCredentialStoreTests runs against the real Credential Manager.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class FallbackCredentialStoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "IcarusStarlinkTests_Secrets", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public void FileStore_RoundTrips_AndTheFileHoldsNoPlainText()
    {
        var store = new DpapiFileCredentialStore(_folder);

        store.Save("IcarusStarlink:NexusApiKey", "nexus-key-1234567890");

        Assert.Equal("nexus-key-1234567890", store.Read("IcarusStarlink:NexusApiKey"));
        var file = Assert.Single(Directory.GetFiles(_folder));
        Assert.DoesNotContain("nexus-key", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(file)));
        Assert.DoesNotContain("NexusApiKey", Path.GetFileName(file));
    }

    [Fact]
    public void FileStore_AFileCopiedUnderAnotherTargetsName_DoesntDecrypt()
    {
        var store = new DpapiFileCredentialStore(_folder);
        store.Save("Target_A", "secret-a");
        var a = Assert.Single(Directory.GetFiles(_folder));
        store.Save("Target_B", "secret-b");
        var b = Assert.Single(Directory.GetFiles(_folder), f => f != a);

        File.Copy(a, b, overwrite: true);

        Assert.Null(store.Read("Target_B"));
        Assert.Equal("secret-a", store.Read("Target_A"));
    }

    [Fact]
    public void FileStore_NothingSaved_ReadsNull_AndDeleteIsANoOp()
    {
        var store = new DpapiFileCredentialStore(_folder);

        Assert.Null(store.Read("Nothing_Here"));
        store.Delete("Nothing_Here");
    }

    [Fact]
    public void CredentialManagerRefuses_TheSecretIsKeptInTheFile_AndReadBack()
    {
        var file = new DpapiFileCredentialStore(_folder);
        var store = new FallbackCredentialStore(new RefusingStore(), file);

        store.Save("IcarusStarlink:NexusApiKey", "kept-anyway");

        Assert.Equal("kept-anyway", store.Read("IcarusStarlink:NexusApiKey"));
        Assert.Equal("kept-anyway", file.Read("IcarusStarlink:NexusApiKey"));

        store.Delete("IcarusStarlink:NexusApiKey");
        Assert.Null(store.Read("IcarusStarlink:NexusApiKey"));
    }

    [Fact]
    public void CredentialManagerWorks_ItKeepsTheSecret_AndAnOldFileCopyIsCleared()
    {
        var file = new DpapiFileCredentialStore(_folder);
        file.Save("IcarusStarlink:NexusApiKey", "old-key");
        var primary = new MemoryStore();
        var store = new FallbackCredentialStore(primary, file);

        store.Save("IcarusStarlink:NexusApiKey", "new-key");

        Assert.Equal("new-key", primary.Read("IcarusStarlink:NexusApiKey"));
        Assert.Null(file.Read("IcarusStarlink:NexusApiKey"));

        // Deleted from Credential Manager later: the old file copy can't come back.
        store.Delete("IcarusStarlink:NexusApiKey");
        Assert.Null(store.Read("IcarusStarlink:NexusApiKey"));
    }

    private sealed class RefusingStore : ICredentialStore
    {
        public void Save(string target, string secret) => throw new InvalidOperationException("Windows Credential Manager write failed (Win32 error 1312).");

        public string? Read(string target) => null;

        public void Delete(string target)
        {
        }
    }

    private sealed class MemoryStore : ICredentialStore
    {
        private readonly Dictionary<string, string> _secrets = [];

        public void Save(string target, string secret) => _secrets[target] = secret;

        public string? Read(string target) => _secrets.GetValueOrDefault(target);

        public void Delete(string target) => _secrets.Remove(target);
    }
}
