using System.Security.AccessControl;
using System.Security.Principal;
using CSL.Vpn.WindowsService;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CSL.Vpn.WindowsService.Tests;

public sealed class ClientIdentityStoreTests
{
    [Fact]
    public void Revocation_marker_blocks_only_matching_device_and_can_be_cleared()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"csl-vpn-{Guid.NewGuid():N}");
        var identityPath = Path.Combine(directory, "identity.json");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ControlPlane:IdentityFile"] = identityPath,
            })
            .Build();
        var store = new ClientIdentityStore(
            NullLogger<ClientIdentityStore>.Instance, configuration);
        var revokedId = Guid.NewGuid();
        var otherId = Guid.NewGuid();

        try
        {
            store.MarkRevoked(revokedId);
            Assert.True(store.IsRevoked(revokedId));
            Assert.False(store.IsRevoked(otherId));

            store.ClearRevoked(revokedId);
            Assert.False(store.IsRevoked(revokedId));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void Save_and_load_keep_identity_acl_restricted_to_well_known_admin_sids()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"csl-vpn-{Guid.NewGuid():N}");
        var identityPath = Path.Combine(directory, "identity.json");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ControlPlane:IdentityFile"] = identityPath,
            })
            .Build();
        var store = new ClientIdentityStore(
            NullLogger<ClientIdentityStore>.Instance, configuration);
        var identity = new ClientIdentity(Guid.NewGuid(), "test-credential");

        try
        {
            store.Save(identity);

            var directoryAcl = new DirectoryInfo(directory).GetAccessControl();
            var fileAcl = new FileInfo(identityPath).GetAccessControl();
            Assert.True(directoryAcl.AreAccessRulesProtected);
            Assert.True(fileAcl.AreAccessRulesProtected);

            var directoryAllowedSids = directoryAcl.GetAccessRules(
                    includeExplicit: true,
                    includeInherited: true,
                    targetType: typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Where(rule => rule.AccessControlType == AccessControlType.Allow)
                .Select(rule => (SecurityIdentifier)rule.IdentityReference)
                .ToHashSet();
            Assert.Contains(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), directoryAllowedSids);

            var allowedSids = fileAcl.GetAccessRules(
                    includeExplicit: true,
                    includeInherited: true,
                    targetType: typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Where(rule => rule.AccessControlType == AccessControlType.Allow)
                .Select(rule => (SecurityIdentifier)rule.IdentityReference)
                .ToHashSet();

            Assert.Equal(2, allowedSids.Count);
            Assert.Contains(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), allowedSids);
            Assert.Contains(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), allowedSids);
            Assert.Equal(identity, store.TryLoad());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}
