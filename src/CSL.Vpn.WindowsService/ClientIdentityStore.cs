using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace CSL.Vpn.WindowsService;

public sealed record ClientIdentity(Guid DeviceId, string Credential);

/// <summary>
/// Persists the device identity under ProgramData. The device GUID lives in
/// device-id.txt and survives credential rotation and reinstalls; the
/// credential lives in identity.json with ACLs restricted to SYSTEM and
/// Administrators (best effort — a failure is logged, not fatal).
/// </summary>
public sealed class ClientIdentityStore(ILogger<ClientIdentityStore> logger, IConfiguration configuration)
{
    private string IdentityFile =>
        configuration["ControlPlane:IdentityFile"] ?? @"C:\ProgramData\CSL VPN\identity.json";

    private string DirectoryPath => Path.GetDirectoryName(IdentityFile)!;

    private string DeviceIdFile => Path.Combine(DirectoryPath, "device-id.txt");

    private string RevokedDeviceIdFile => Path.Combine(DirectoryPath, "revoked-device-id.txt");

    public ClientIdentity? TryLoad()
    {
        try
        {
            if (!File.Exists(IdentityFile))
            {
                return null;
            }

            RestrictDirectoryAcl(DirectoryPath);
            RestrictFileAcl(IdentityFile);
            var identity = JsonSerializer.Deserialize<ClientIdentity>(File.ReadAllText(IdentityFile));
            return identity is { Credential.Length: > 0 } ? identity : null;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not securely read the stored device identity; will enroll again.");
            return null;
        }
    }

    public Guid LoadOrCreateDeviceId()
    {
        var existing = TryLoad();
        if (existing is not null)
        {
            return existing.DeviceId;
        }

        try
        {
            if (File.Exists(DeviceIdFile)
                && Guid.TryParse(File.ReadAllText(DeviceIdFile).Trim(), out var persisted)
                && persisted != Guid.Empty)
            {
                return persisted;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not read the persisted device id; a new one will be created.");
        }

        var created = Guid.NewGuid();
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            File.WriteAllText(DeviceIdFile, created.ToString("D"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not persist the device id; it will change on restart.");
        }

        return created;
    }

    public void Save(ClientIdentity identity)
    {
        Directory.CreateDirectory(DirectoryPath);
        RestrictDirectoryAcl(DirectoryPath);

        var temporaryFile = IdentityFile + ".new";
        try
        {
            File.WriteAllText(temporaryFile, JsonSerializer.Serialize(identity));
            RestrictFileAcl(temporaryFile);
            File.Move(temporaryFile, IdentityFile, overwrite: true);
            File.WriteAllText(DeviceIdFile, identity.DeviceId.ToString("D"));
            ClearRevoked(identity.DeviceId);
        }
        catch
        {
            TryDelete(temporaryFile);
            throw;
        }
    }

    public bool IsRevoked(Guid deviceId)
    {
        try
        {
            return File.Exists(RevokedDeviceIdFile)
                && Guid.TryParse(File.ReadAllText(RevokedDeviceIdFile).Trim(), out var revokedId)
                && revokedId == deviceId;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not read the device revocation marker.");
            return false;
        }
    }

    public void MarkRevoked(Guid deviceId)
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            RestrictDirectoryAcl(DirectoryPath);
            File.WriteAllText(RevokedDeviceIdFile, deviceId.ToString("D"));
            RestrictFileAcl(RevokedDeviceIdFile);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogError(exception, "Could not persist the device revocation marker.");
        }
    }

    public void ClearRevoked(Guid deviceId)
    {
        try
        {
            if (File.Exists(RevokedDeviceIdFile)
                && Guid.TryParse(File.ReadAllText(RevokedDeviceIdFile).Trim(), out var revokedId)
                && revokedId == deviceId)
            {
                File.Delete(RevokedDeviceIdFile);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not clear the device revocation marker.");
        }
    }

    public void Delete()
    {
        try
        {
            if (File.Exists(IdentityFile))
            {
                File.Delete(IdentityFile);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not delete the identity file.");
        }
    }

    private static void RestrictDirectoryAcl(string path)
    {
        var directory = new DirectoryInfo(path);
        var security = directory.GetAccessControl();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        security.SetAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        security.SetAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

    private static void RestrictFileAcl(string path)
    {
        var file = new FileInfo(path);
        var security = file.GetAccessControl();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        security.SetAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        file.SetAccessControl(security);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
