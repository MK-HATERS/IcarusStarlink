using IcarusStarlink.Core.Secrets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace IcarusStarlink.Storage.Secrets;

/// <summary>
/// Credential Manager first; when Windows refuses to store a secret there (Win32 error 1312 on
/// some PCs), the secret goes to the fallback store instead, so the Nexus key or FTP password is
/// still kept. A read takes Credential Manager's copy when it has one. A secret Credential Manager
/// took clears any fallback copy, so an old one can't come back after a later delete.
/// </summary>
public sealed class FallbackCredentialStore(ICredentialStore primary, ICredentialStore fallback, ILogger<FallbackCredentialStore>? logger = null) : ICredentialStore
{
    private readonly ILogger _logger = logger ?? NullLogger<FallbackCredentialStore>.Instance;

    public void Save(string target, string secret)
    {
        try
        {
            primary.Save(target, secret);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning("Credential Manager refused {Target} ({Reason}); keeping it in Starlink's encrypted secrets folder instead.", target, ex.Message);
            fallback.Save(target, secret);
            return;
        }

        fallback.Delete(target);
    }

    public string? Read(string target) => primary.Read(target) ?? fallback.Read(target);

    public void Delete(string target)
    {
        primary.Delete(target);
        fallback.Delete(target);
    }
}
