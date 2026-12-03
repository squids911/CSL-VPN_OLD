using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace CSL.Vpn.ControlPlane.Security;

/// <summary>
/// Reconciles each device's GUID username to its one reserved IPv4 address
/// using SoftEther's Virtual Hub Access List JSON-RPC API. A per-user allow
/// rule for the assigned /32 precedes a per-user deny-all rule. The hub's
/// ApplyIPv4AccessListOnArpPacket option makes the same policy cover ARP.
/// </summary>
public sealed class SoftEtherIpBindingService(
    IConfiguration configuration,
    NpgsqlDataSource dataSource,
    IHttpClientFactory httpClientFactory,
    ILogger<SoftEtherIpBindingService> logger) : BackgroundService
{
    private const string RulePrefix = "CSL-IP-BINDING:v1:";
    private const string ArpOptionName = "ApplyIPv4AccessListOnArpPacket";
    private readonly bool _enabled = configuration.GetValue("SoftEther:Enabled", false);
    private readonly string _apiUrl = configuration["SoftEther:ApiUrl"] ?? "";
    private readonly string _hubName = configuration["SoftEther:HubName"] ?? "CSL";
    private readonly string _adminPassword = configuration["SoftEther:AdminPassword"] ?? "";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled)
        {
            logger.LogInformation("SoftEther per-device IP binding is disabled.");
            return;
        }

        // Invalidate readiness before validating configuration. A broken endpoint or
        // credential must never leave old policy markers usable by RADIUS.
        await using (var reset = dataSource.CreateCommand(
            "UPDATE devices SET vpn_policy_synced_at = NULL WHERE revoked_at IS NULL"))
        {
            await reset.ExecuteNonQueryAsync(stoppingToken);
        }

        if (!IsConfigurationValid(_apiUrl, _hubName, _adminPassword))
        {
            // Readiness has already been cleared above, so RADIUS is fail-closed.
            // Do not throw: an unhandled exception in a BackgroundService stops
            // the whole host (enrollment, sessions and the admin UI) and would
            // turn a configuration typo into a full control-plane outage.
            logger.LogCritical(
                "SoftEther IP binding is enabled but misconfigured (ApiUrl, HubName or AdminPassword). " +
                "Reconciliation is stopped and RADIUS remains fail-closed for every device until the " +
                "configuration is fixed and the API is restarted.");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReconcileAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "SoftEther IP-binding reconciliation failed; RADIUS remains fail-closed for unsynchronized devices.");
            }

            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
    }

    /// <summary>
    /// SoftEther admin API access requires HTTPS /api/, a hub name and an
    /// administrator password. Exposed for unit tests so the fail-closed
    /// configuration guard stays covered.
    /// </summary>
    public static bool IsConfigurationValid(string apiUrl, string hubName, string adminPassword) =>
        Uri.TryCreate(apiUrl, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.AbsolutePath.EndsWith("/api/", StringComparison.Ordinal) &&
        !string.IsNullOrWhiteSpace(hubName) &&
        !string.IsNullOrEmpty(adminPassword);

    private async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        using var client = httpClientFactory.CreateClient(nameof(SoftEtherIpBindingService));
        client.Timeout = TimeSpan.FromSeconds(10);

        await EnsureArpFilteringAsync(client, cancellationToken);
        var devices = await LoadReservedDevicesAsync(cancellationToken);
        var currentRules = await LoadAccessRulesAsync(client, cancellationToken);
        var managed = currentRules.Where(rule => rule.Note_utf.StartsWith(RulePrefix, StringComparison.Ordinal)).ToList();
        if (currentRules.Any(rule =>
                !rule.Note_utf.StartsWith(RulePrefix, StringComparison.Ordinal) &&
                rule.Priority_u32 is 1 or 2))
        {
            throw new InvalidOperationException(
                "SoftEther Access List priorities 1 and 2 are reserved for CSL device IP binding; move conflicting administrator rules to priority 3 or higher.");
        }

        var desiredNotes = new HashSet<string>(StringComparer.Ordinal);

        // Add the deny rule first for a new identity. The allow /32 has a
        // numerically smaller priority and therefore wins only for that IP.
        foreach (var device in devices)
        {
            var username = device.DeviceId.ToString("D");
            var denyNote = $"{RulePrefix}{username}:deny";
            var allowNote = $"{RulePrefix}{username}:allow:{device.Address}";
            desiredNotes.Add(denyNote);
            desiredNotes.Add(allowNote);

            var currentDenyRules = managed.Where(rule => rule.Note_utf == denyNote).ToList();
            var currentAllowRules = managed.Where(rule => rule.Note_utf == allowNote).ToList();
            var policyAlreadyMatches =
                currentDenyRules.Count == 1 &&
                Matches(currentDenyRules[0], username, "0.0.0.0", "0.0.0.0", discard: true, priority: 2) &&
                currentAllowRules.Count == 1 &&
                Matches(currentAllowRules[0], username, device.Address, "255.255.255.255", discard: false, priority: 1);

            if (!policyAlreadyMatches)
            {
                // Stop issuing new RADIUS accepts for this GUID before changing
                // its ACL (especially when its reserved address was reassigned).
                await using var invalidate = dataSource.CreateCommand("""
                    UPDATE devices SET vpn_policy_synced_at = NULL
                    WHERE id = @id AND revoked_at IS NULL
                    """);
                invalidate.Parameters.AddWithValue("id", device.DeviceId);
                await invalidate.ExecuteNonQueryAsync(cancellationToken);
            }

            var denyRules = managed.Where(rule => rule.Note_utf == denyNote).ToList();
            if (denyRules.Count != 1 || !Matches(denyRules[0], username, "0.0.0.0", "0.0.0.0", discard: true, priority: 2))
            {
                foreach (var oldRule in denyRules)
                {
                    await DeleteAccessRuleAsync(client, oldRule.Id_u32, cancellationToken);
                }

                await AddAccessRuleAsync(client, BuildRule(username, denyNote, discard: true,
                    sourceAddress: "0.0.0.0", sourceMask: "0.0.0.0", priority: 2), cancellationToken);
            }

            var allowRules = managed.Where(rule => rule.Note_utf == allowNote).ToList();
            if (allowRules.Count != 1 || !Matches(allowRules[0], username, device.Address, "255.255.255.255", discard: false, priority: 1))
            {
                foreach (var oldRule in allowRules)
                {
                    await DeleteAccessRuleAsync(client, oldRule.Id_u32, cancellationToken);
                }

                await AddAccessRuleAsync(client, BuildRule(username, allowNote, discard: false,
                    sourceAddress: device.Address, sourceMask: "255.255.255.255", priority: 1), cancellationToken);
            }
        }

        // Remove stale allow rules (e.g. after address reassignment) and
        // policies for revoked devices. Never touch rules not owned by us.
        var refreshedRules = await LoadAccessRulesAsync(client, cancellationToken);
        foreach (var stale in refreshedRules.Where(rule =>
                     rule.Note_utf.StartsWith(RulePrefix, StringComparison.Ordinal) &&
                     !desiredNotes.Contains(rule.Note_utf)))
        {
            await DeleteAccessRuleAsync(client, stale.Id_u32, cancellationToken);
        }

        await using (var clearUnassigned = dataSource.CreateCommand("""
            UPDATE devices
            SET vpn_policy_synced_at = NULL
            WHERE revoked_at IS NULL
              AND NOT EXISTS (SELECT 1 FROM address_pool a WHERE a.reserved_by = devices.id)
            """))
        {
            await clearUnassigned.ExecuteNonQueryAsync(cancellationToken);
        }

        // Read back the final Access List and only mark a device ready when
        // both exact rules are present exactly once. API success alone is not
        // treated as proof that the effective ACL matches the database.
        var finalRules = await LoadAccessRulesAsync(client, cancellationToken);
        foreach (var device in devices)
        {
            var username = device.DeviceId.ToString("D");
            var denyNote = $"{RulePrefix}{username}:deny";
            var allowNote = $"{RulePrefix}{username}:allow:{device.Address}";
            var denyRules = finalRules.Where(rule => rule.Note_utf == denyNote).ToList();
            var allowRules = finalRules.Where(rule => rule.Note_utf == allowNote).ToList();
            if (denyRules.Count != 1 ||
                !Matches(denyRules[0], username, "0.0.0.0", "0.0.0.0", discard: true, priority: 2) ||
                allowRules.Count != 1 ||
                !Matches(allowRules[0], username, device.Address, "255.255.255.255", discard: false, priority: 1))
            {
                throw new InvalidOperationException($"SoftEther did not confirm the exact IP binding rules for device {username}.");
            }

            await using var mark = dataSource.CreateCommand("""
                UPDATE devices
                SET vpn_policy_synced_at = now()
                WHERE id = @id AND revoked_at IS NULL
                  AND EXISTS (
                      SELECT 1 FROM address_pool
                      WHERE reserved_by = @id AND host(address) = @address)
                """);
            mark.Parameters.AddWithValue("id", device.DeviceId);
            mark.Parameters.AddWithValue("address", device.Address);
            await mark.ExecuteNonQueryAsync(cancellationToken);
        }

        logger.LogInformation("SoftEther IP binding reconciled for {DeviceCount} active devices.", devices.Count);
    }

    private async Task EnsureArpFilteringAsync(HttpClient client, CancellationToken cancellationToken)
    {
        var result = await CallAsync(client, "GetHubAdminOptions",
            new { HubName_str = _hubName, AdminOptionList = Array.Empty<object>() }, cancellationToken);
        var options = result.GetProperty("AdminOptionList").EnumerateArray()
            .Select(item => new Dictionary<string, object?>
            {
                ["Name_str"] = item.GetProperty("Name_str").GetString() ?? "",
                ["Value_u32"] = item.GetProperty("Value_u32").GetUInt32(),
                ["Descrption_utf"] = item.TryGetProperty("Descrption_utf", out var description)
                    ? description.GetString() ?? "" : ""
            }).ToList();

        var arpOption = options.FirstOrDefault(option =>
            string.Equals((string?)option["Name_str"], ArpOptionName, StringComparison.Ordinal));
        var updateRequired = arpOption is null ||
            Convert.ToUInt32(arpOption["Value_u32"], System.Globalization.CultureInfo.InvariantCulture) != 1;
        if (arpOption is null)
        {
            options.Add(new Dictionary<string, object?>
            {
                ["Name_str"] = ArpOptionName,
                ["Value_u32"] = 1,
                ["Descrption_utf"] = "Apply IPv4 Access List rules to ARP packets"
            });
        }
        else if (updateRequired)
        {
            arpOption["Value_u32"] = 1;
        }

        if (updateRequired)
        {
            await CallAsync(client, "SetHubAdminOptions",
                new { HubName_str = _hubName, AdminOptionList = options }, cancellationToken);
        }

        var verified = await CallAsync(client, "GetHubAdminOptions",
            new { HubName_str = _hubName, AdminOptionList = Array.Empty<object>() }, cancellationToken);
        var arpEnabled = verified.GetProperty("AdminOptionList").EnumerateArray().Any(item =>
            item.GetProperty("Name_str").GetString() == ArpOptionName &&
            item.GetProperty("Value_u32").GetUInt32() == 1);
        if (!arpEnabled)
        {
            throw new InvalidOperationException("SoftEther did not confirm ApplyIPv4AccessListOnArpPacket=1.");
        }
    }

    private async Task<List<DeviceAddress>> LoadReservedDevicesAsync(CancellationToken cancellationToken)
    {
        var devices = new List<DeviceAddress>();
        await using var command = dataSource.CreateCommand("""
            SELECT d.id, host(a.address)
            FROM devices d
            JOIN address_pool a ON a.reserved_by = d.id
            WHERE d.revoked_at IS NULL
            ORDER BY d.id
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            devices.Add(new DeviceAddress(reader.GetGuid(0), reader.GetString(1)));
        }

        return devices;
    }

    private async Task<List<AccessRule>> LoadAccessRulesAsync(HttpClient client, CancellationToken cancellationToken)
    {
        var result = await CallAsync(client, "EnumAccess",
            new { HubName_str = _hubName, AccessList = Array.Empty<object>() }, cancellationToken);
        if (!result.TryGetProperty("AccessList", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("SoftEther EnumAccess returned no AccessList array.");
        }

        return JsonSerializer.Deserialize<List<AccessRule>>(list.GetRawText()) ?? [];
    }

    private async Task AddAccessRuleAsync(
        HttpClient client, Dictionary<string, object?> rule, CancellationToken cancellationToken)
    {
        await CallAsync(client, "AddAccess",
            new { HubName_str = _hubName, AccessListSingle = new[] { rule } }, cancellationToken);
    }

    private async Task DeleteAccessRuleAsync(HttpClient client, uint id, CancellationToken cancellationToken)
    {
        await CallAsync(client, "DeleteAccess",
            new { HubName_str = _hubName, Id_u32 = id }, cancellationToken);
    }

    private static bool Matches(
        AccessRule rule, string username, string sourceAddress, string sourceMask, bool discard, uint priority) =>
        rule.Active_bool &&
        !rule.IsIPv6_bool &&
        rule.SrcUsername_str == username &&
        rule.SrcIpAddress_ip == sourceAddress &&
        rule.SrcSubnetMask_ip == sourceMask &&
        rule.Discard_bool == discard &&
        rule.Priority_u32 == priority;

    private async Task<JsonElement> CallAsync(
        HttpClient client, string method, object parameters, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _apiUrl);
        request.Headers.Add("X-VPNADMIN-HUBNAME", _hubName);
        request.Headers.Add("X-VPNADMIN-PASSWORD", _adminPassword);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = Guid.NewGuid().ToString("N"),
            method,
            @params = parameters
        }), Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        if (document.RootElement.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
        {
            throw new InvalidOperationException($"SoftEther JSON-RPC {method} failed: {error.GetRawText()}");
        }

        if (!document.RootElement.TryGetProperty("result", out var result))
        {
            throw new InvalidOperationException($"SoftEther JSON-RPC {method} returned no result.");
        }

        return result.Clone();
    }

    public static Dictionary<string, object?> BuildRule(
        string username, string note, bool discard, string sourceAddress, string sourceMask, uint priority) => new()
    {
        ["Note_utf"] = note,
        ["Active_bool"] = true,
        ["Priority_u32"] = priority,
        ["Discard_bool"] = discard,
        ["IsIPv6_bool"] = false,
        ["SrcIpAddress_ip"] = sourceAddress,
        ["SrcSubnetMask_ip"] = sourceMask,
        ["SrcUsername_str"] = username,
        ["Protocol_u32"] = 0u,
    };

    private sealed record DeviceAddress(Guid DeviceId, string Address);

    private sealed class AccessRule
    {
        [JsonPropertyName("Id_u32")] public uint Id_u32 { get; set; }
        [JsonPropertyName("Note_utf")] public string Note_utf { get; set; } = "";
        [JsonPropertyName("Priority_u32")] public uint Priority_u32 { get; set; }
        [JsonPropertyName("Active_bool")] public bool Active_bool { get; set; }
        [JsonPropertyName("IsIPv6_bool")] public bool IsIPv6_bool { get; set; }
        [JsonPropertyName("Discard_bool")] public bool Discard_bool { get; set; }
        [JsonPropertyName("SrcUsername_str")] public string SrcUsername_str { get; set; } = "";
        [JsonPropertyName("SrcIpAddress_ip")] public string SrcIpAddress_ip { get; set; } = "";
        [JsonPropertyName("SrcSubnetMask_ip")] public string SrcSubnetMask_ip { get; set; } = "";
    }
}
