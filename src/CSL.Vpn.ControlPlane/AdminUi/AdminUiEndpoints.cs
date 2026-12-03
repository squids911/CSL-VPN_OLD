using System.Net;
using System.Text;
using System.Text.Json;
using CSL.Vpn.ControlPlane.Security;
using Npgsql;

namespace CSL.Vpn.ControlPlane.AdminUi;

/// <summary>
/// Minimal server-rendered operator UI at /admin/ui. Cookie sessions
/// (HMAC-stamped, see AdminUiAuth), CSRF tokens on every form, strict
/// security headers, a same-origin context-menu script, and rate-limited login.
/// </summary>
public static class AdminUiEndpoints
{
    public static void MapAdminUiEndpoints(this WebApplication app)
    {
        app.UseWhen(
            context => context.Request.Path.StartsWithSegments("/admin/ui"),
            branch => branch.Use(SecurityHeadersAsync));

        var ui = app.MapGroup("/admin/ui");

        ui.MapGet("/login", () => Page("CSL VPN — sign in", LoginForm(null)));
        ui.MapPost("/login", LoginAsync).RequireRateLimiting("adminui");
        ui.MapPost("/logout", Logout).AddEndpointFilter(AuthFilter).AddEndpointFilter(CsrfFilter);

        ui.MapGet("/", DashboardAsync).AddEndpointFilter(AuthFilter);
        ui.MapPost("/network-password", SetNetworkPasswordAsync)
            .AddEndpointFilter(AuthFilter).AddEndpointFilter(CsrfFilter);
        ui.MapPost("/update", RequestServerUpdateAsync)
            .AddEndpointFilter(AuthFilter).AddEndpointFilter(CsrfFilter);
        ui.MapPost("/devices/{deviceId:guid}/revoke", RevokeAsync)
            .AddEndpointFilter(AuthFilter).AddEndpointFilter(CsrfFilter);
        ui.MapPost("/devices/{deviceId:guid}/name", RenameAsync)
            .AddEndpointFilter(AuthFilter).AddEndpointFilter(CsrfFilter);
        ui.MapGet("/devices/{deviceId:guid}/rdp", DownloadRdpAsync).AddEndpointFilter(AuthFilter);
        ui.MapGet("/devices/{deviceId:guid}/logs", DeviceLogsAsync).AddEndpointFilter(AuthFilter);
        ui.MapGet("/admin.js", () => Results.Text(AdminScript, "application/javascript; charset=utf-8"));
    }

    // ---- handlers ----

    private static async Task<IResult> LoginAsync(
        HttpContext http, IConfiguration configuration, ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("CSL.Vpn.ControlPlane.AdminUi");
        var adminKey = configuration["AdminApiKey"];
        if (string.IsNullOrEmpty(adminKey))
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var form = await http.Request.ReadFormAsync();
        var key = form["key"].ToString();

        var match = key.Length > 0 && KeysMatch(key, adminKey);
        if (!match)
        {
            // Never log the submitted key, only the fact of the failed attempt.
            logger.LogWarning(
                "Admin UI sign-in rejected from {RemoteIp}.",
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown");
            return Page("CSL VPN — sign in", LoginForm("Invalid key."), StatusCodes.Status401Unauthorized);
        }

        logger.LogInformation(
            "Admin UI sign-in accepted from {RemoteIp}.",
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown");

        var cookieValue = AdminUiAuth.IssueCookieValue(adminKey, DateTimeOffset.UtcNow);
        var secure = AdminUiAuth.IsSecureRequest(http, configuration);
        if (!secure)
        {
            // The session cookie is HMAC-signed but not encrypted, so over plain
            // HTTP it could be captured and replayed. Keep the session for
            // on-site/loopback administration behind the host firewall, but
            // report the downgrade prominently. Serve the public UI over HTTPS
            // through NPM and set RateLimiting:TrustedProxyIp to get Secure.
            logger.LogWarning(
                "Admin UI session issued over a non-HTTPS request from {RemoteIp}; the cookie is not marked Secure.",
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        }

        http.Response.Cookies.Append(AdminUiAuth.CookieName, cookieValue, new CookieOptions
        {
            HttpOnly = true,
            Secure = secure,
            SameSite = SameSiteMode.Strict,
            Expires = DateTimeOffset.UtcNow.Add(AdminUiAuth.SessionLifetime),
            Path = "/admin/ui",
        });
        return Results.Redirect("/admin/ui/");
    }

    private static IResult Logout(HttpContext http, ILoggerFactory loggerFactory)
    {
        loggerFactory.CreateLogger("CSL.Vpn.ControlPlane.AdminUi").LogInformation(
            "Admin UI sign-out from {RemoteIp}.", http.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        http.Response.Cookies.Delete(AdminUiAuth.CookieName, new CookieOptions { Path = "/admin/ui" });
        return Results.Redirect("/admin/ui/login");
    }

    private static async Task<IResult> DashboardAsync(
        HttpContext http, IConfiguration configuration, NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        return await RenderDashboardAsync(http, configuration, dataSource, null, cancellationToken);
    }

    private static async Task<IResult> RequestServerUpdateAsync(
        HttpContext http, IConfiguration configuration, CancellationToken cancellationToken)
    {
        var requestPath = configuration["Updater:RequestPath"];
        if (string.IsNullOrWhiteSpace(requestPath))
            return Results.Problem("Server updater is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);

        try
        {
            var directory = Path.GetDirectoryName(requestPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            if (File.Exists(requestPath))
                return Results.Redirect("/admin/ui/");

            await File.WriteAllTextAsync(
                requestPath, DateTimeOffset.UtcNow.ToString("O"), cancellationToken);
            return Results.Redirect("/admin/ui/");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Results.Problem("Could not request a server update. Check the host updater installation.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> SetNetworkPasswordAsync(
        HttpContext http, NpgsqlDataSource dataSource, ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var form = await http.Request.ReadFormAsync(cancellationToken);
        var password = form["networkPassword"].ToString();
        var confirmation = form["confirmPassword"].ToString();
        if (password.Length < 8 || password.Length > 256 || password.Any(char.IsControl))
            return Results.BadRequest("Network password must contain 8–256 printable characters.");
        if (!string.Equals(password, confirmation, StringComparison.Ordinal))
            return Results.BadRequest("Password confirmation does not match.");

        var (salt, hash) = NetworkPasswordService.CreateVerifier(password);
        await using var command = dataSource.CreateCommand("""
            INSERT INTO network_settings (id, password_salt, password_hash, password_updated_at)
            VALUES (1, @salt, @hash, now())
            ON CONFLICT (id) DO UPDATE
            SET password_salt = EXCLUDED.password_salt,
                password_hash = EXCLUDED.password_hash,
                password_updated_at = now()
            """);
        command.Parameters.AddWithValue("salt", salt);
        command.Parameters.AddWithValue("hash", hash);
        await command.ExecuteNonQueryAsync(cancellationToken);
        loggerFactory.CreateLogger("CSL.Vpn.ControlPlane.AdminUi").LogInformation(
            "Shared network password was rotated from {RemoteIp}.",
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown");

        return Results.Redirect("/admin/ui/");
    }

    private static async Task<IResult> RevokeAsync(
        Guid deviceId, HttpContext http, NpgsqlDataSource dataSource,
        ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        var result = await DeviceMaintenance.RevokeDeviceAsync(dataSource, deviceId, cancellationToken);
        loggerFactory.CreateLogger("CSL.Vpn.ControlPlane.AdminUi").LogWarning(
            "Device {DeviceId} revoke requested from {RemoteIp}: {Result}.",
            deviceId, http.Connection.RemoteIpAddress?.ToString() ?? "unknown", result);
        return Results.Redirect("/admin/ui/");
    }

    private static async Task<IResult> RenameAsync(
        Guid deviceId, HttpContext http, NpgsqlDataSource dataSource, ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var form = await http.Request.ReadFormAsync(cancellationToken);
        var name = form["displayName"].ToString().Trim();
        if (name.Length is 0 or > 100)
            return Results.BadRequest("Display name must contain 1–100 characters.");

        // Pre-check with the same normalisation as the unique index so the UI
        // shows a clear message instead of relying on a database exception.
        await using (var duplicate = dataSource.CreateCommand(
            "SELECT 1 FROM devices WHERE lower(display_name) = lower(@name) AND id <> @id LIMIT 1"))
        {
            duplicate.Parameters.AddWithValue("name", name);
            duplicate.Parameters.AddWithValue("id", deviceId);
            if (await duplicate.ExecuteScalarAsync(cancellationToken) is not null)
            {
                return Results.Conflict("A device with this display name already exists.");
            }
        }

        await using var command = dataSource.CreateCommand(
            "UPDATE devices SET display_name = @name WHERE id = @id AND revoked_at IS NULL");
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("id", deviceId);
        try
        {
            var changed = await command.ExecuteNonQueryAsync(cancellationToken);
            if (changed == 0) return Results.NotFound();
            loggerFactory.CreateLogger("CSL.Vpn.ControlPlane.AdminUi").LogInformation(
                "Device {DeviceId} renamed to {DisplayName} from {RemoteIp}.",
                deviceId, name, http.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        }
        catch (PostgresException exception)
            when (exception.SqlState == PostgresErrorCodes.UniqueViolation
                  && exception.ConstraintName == "devices_display_name_lower_uq")
        {
            return Results.Conflict("A device with this display name already exists.");
        }

        return Results.Redirect("/admin/ui/");
    }

    private static async Task<IResult> DownloadRdpAsync(
        Guid deviceId, NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT host(a.address) FROM devices d
            JOIN address_pool a ON a.reserved_by = d.id
            WHERE d.id = @id AND d.revoked_at IS NULL
            """);
        command.Parameters.AddWithValue("id", deviceId);
        var address = (string?)await command.ExecuteScalarAsync(cancellationToken);
        if (!System.Net.IPAddress.TryParse(address, out var parsed)
            || parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return Results.NotFound();

        var content = Encoding.UTF8.GetBytes(
            $"full address:s:{parsed}\r\nprompt for credentials:i:1\nadministrative session:i:0\n");
        return Results.File(content, "application/x-rdp", $"CSL-VPN-{parsed}.rdp");
    }

    private static async Task<IResult> DeviceLogsAsync(
        Guid deviceId, HttpContext http, IConfiguration configuration,
        NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT d.display_name, s.started_at, s.last_heartbeat, s.ended_at
            FROM devices d LEFT JOIN sessions s ON s.device_id = d.id
            WHERE d.id = @id
            ORDER BY s.started_at DESC NULLS LAST
            LIMIT 200
            """);
        command.Parameters.AddWithValue("id", deviceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();

        var name = reader.GetString(0);
        var body = new StringBuilder($"<h2>Connection logs — {E(name)}</h2><p><a href=\"/admin/ui/\">Back to devices</a></p>");
        body.Append("<table><tr><th>Session started (UTC)</th><th>Last heartbeat (UTC)</th><th>Disconnected (UTC)</th></tr>");
        do
        {
            if (await reader.IsDBNullAsync(1, cancellationToken))
            {
                body.Append("<tr><td colspan=\"3\">No connection history yet.</td></tr>");
                break;
            }
            var started = reader.GetFieldValue<DateTimeOffset>(1);
            var heartbeat = reader.GetFieldValue<DateTimeOffset>(2);
            var ended = await reader.IsDBNullAsync(3, cancellationToken) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(3);
            body.Append($"<tr><td>{Fmt(started)}</td><td>{Fmt(heartbeat)}</td><td>{Fmt(ended)}</td></tr>");
        } while (await reader.ReadAsync(cancellationToken));
        body.Append("</table><p class=\"muted\">These are control-plane session events and heartbeat timestamps, not raw Windows Event Viewer logs.</p>");
        return Page("CSL VPN — device logs", body.ToString());
    }

    private const string AdminScript = """
    (() => {
      let menu;
      document.addEventListener('contextmenu', event => {
        const row = event.target.closest('tr[data-device]');
        if (!row) return;
        event.preventDefault();
        menu?.remove();
        menu = document.createElement('div');
        menu.className = 'context-menu';
        const actions = [
          ['Copy IP', async () => { if (row.dataset.ip) await navigator.clipboard.writeText(row.dataset.ip); }],
          ['Connect via RDP', () => { if (row.dataset.ip) location.href = row.dataset.rdp; }],
          ['View logs', () => { location.href = row.dataset.logs; }]
        ];
        for (const [label, action] of actions) {
          const item = document.createElement('button');
          item.type = 'button'; item.textContent = label;
          item.addEventListener('click', () => { action(); menu?.remove(); });
          menu.append(item);
        }
        document.body.append(menu);
        const x = Math.min(event.clientX, innerWidth - menu.offsetWidth - 8);
        const y = Math.min(event.clientY, innerHeight - menu.offsetHeight - 8);
        menu.style.left = Math.max(8, x) + 'px';
        menu.style.top = Math.max(8, y) + 'px';
      });
      document.addEventListener('click', () => menu?.remove());
      document.addEventListener('keydown', event => { if (event.key === 'Escape') menu?.remove(); });
    })();
    """;

    // ---- filters ----

    private static ValueTask<object?> AuthFilter(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;

        var adminKey = http.RequestServices.GetRequiredService<IConfiguration>()["AdminApiKey"];
        if (string.IsNullOrEmpty(adminKey)
            || !AdminUiAuth.IsValidCookie(http.Request.Cookies[AdminUiAuth.CookieName], adminKey, DateTimeOffset.UtcNow))
        {
            return ValueTask.FromResult<object?>(Results.Redirect("/admin/ui/login"));
        }

        return next(context);
    }

    private static async ValueTask<object?> CsrfFilter(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;

        var adminKey = http.RequestServices.GetRequiredService<IConfiguration>()["AdminApiKey"]!;
        var cookie = http.Request.Cookies[AdminUiAuth.CookieName] ?? string.Empty;
        var form = await http.Request.ReadFormAsync();

        if (!AdminUiAuth.IsValidCsrfToken(form["csrf"], cookie, adminKey))
        {
            return Results.BadRequest();
        }

        return await next(context);
    }

    // ---- dashboard ----

    private static async Task<IResult> RenderDashboardAsync(
        HttpContext http, IConfiguration configuration, NpgsqlDataSource dataSource,
        string? banner, CancellationToken cancellationToken)
    {
        var adminKey = configuration["AdminApiKey"]!;
        var cookie = http.Request.Cookies[AdminUiAuth.CookieName] ?? string.Empty;
        var csrf = AdminUiAuth.IssueCsrfToken(cookie, adminKey);

        var devices = await LoadDevicesAsync(dataSource, cancellationToken);
        var passwordUpdatedAt = await LoadNetworkPasswordUpdatedAtAsync(dataSource, cancellationToken);
        var updateStatus = await LoadServerUpdateStatusAsync(configuration, cancellationToken);
        var passwordStatus = passwordUpdatedAt is null
            ? "Not configured — new devices cannot enroll yet."
            : "Last changed " + Fmt(passwordUpdatedAt) + " UTC. Existing enrolled devices keep working when this password changes.";

        var body = new StringBuilder();
        if (banner is not null)
        {
            body.Append(banner);
        }

        body.Append($"""
            <h2>Devices ({devices.Count})</h2>
            <table>
              <tr><th>Name (right-click for actions)</th><th>IP address</th><th>Session</th><th>Last seen (UTC)</th><th>Enrolled (UTC)</th><th>Status</th><th></th></tr>
            """);
        foreach (var device in devices)
        {
            var online = device.RevokedAt is null
                && device.LastSeenAt is not null
                && device.LastSeenAt >= DateTimeOffset.UtcNow.AddMinutes(-2);
            var status = device.RevokedAt is not null
                ? device.RevocationReason == "inactive"
                    ? "<span class=\"offline\">expired — address released</span>"
                    : "<span class=\"bad\">revoked</span>"
                : online ? "<span class=\"ok\">● Online</span>" : "<span class=\"offline\">● Offline</span>";
            var revoke = device.RevokedAt is null || device.RevocationReason == "inactive"
                ? $"""
                    <form method="post" action="/admin/ui/devices/{device.DeviceId}/revoke" style="display:inline">
                      <input type="hidden" name="csrf" value="{csrf}">
                      <button class="danger" type="submit">{(device.RevocationReason == "inactive" ? "Block permanently" : "Revoke")}</button>
                    </form>
                    """
                : string.Empty;
            var rename = device.RevokedAt is null
                ? $"""
                    <form method="post" action="/admin/ui/devices/{device.DeviceId}/name" class="rename">
                      <input type="hidden" name="csrf" value="{csrf}">
                      <input name="displayName" value="{E(device.DisplayName)}" maxlength="100" required aria-label="Device display name">
                      <button type="submit">Save</button>
                    </form>
                    """
                : E(device.DisplayName);
            body.Append($"""
                <tr data-device="{device.DeviceId}"
                    data-ip="{E(device.Address ?? "")}"
                    data-rdp="/admin/ui/devices/{device.DeviceId}/rdp"
                    data-logs="/admin/ui/devices/{device.DeviceId}/logs">
                  <td>{rename}</td>
                  <td><code>{E(device.Address ?? "—")}</code></td>
                  <td>{(device.SessionActive ? "session" : "—")}</td>
                  <td>{Fmt(device.LastSeenAt)}</td>
                  <td>{Fmt(device.EnrolledAt)}</td>
                  <td>{status}</td>
                  <td>{revoke}</td>
                </tr>
                """);
        }

        body.Append($"""
            </table>

            <h2>Server updates</h2>
            <p class="muted">Automatic GitHub Release checks run weekly. Manual checks create a database backup before installing an update.</p>
            <p><strong>{E(updateStatus.Status)}</strong> — {E(updateStatus.Message)}</p>
            <form method="post" action="/admin/ui/update" class="inline">
              <input type="hidden" name="csrf" value="{csrf}">
              <button type="submit">Check for updates and install</button>
            </form>

            <h2>Network password</h2>
            <p class="muted">{passwordStatus}</p>
            <form method="post" action="/admin/ui/network-password" class="inline">
              <input type="hidden" name="csrf" value="{csrf}">
              <label>New password <input type="password" name="networkPassword" minlength="8" maxlength="256" required autocomplete="new-password"></label>
              <label>Confirm <input type="password" name="confirmPassword" minlength="8" maxlength="256" required autocomplete="new-password"></label>
              <button type="submit">Save network password</button>
            </form>
            <p class="muted">Used only to enroll new devices. Stored as a PBKDF2-SHA256 verifier; never displayed again.</p>
            <form method="post" action="/admin/ui/logout" class="inline"><input type="hidden" name="csrf" value="{csrf}"><button type="submit">Sign out</button></form>
            """);
        return Page("CSL VPN — admin", body.ToString());
    }

    private static async Task<List<DeviceRow>> LoadDevicesAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        var devices = new List<DeviceRow>();
        await using var command = dataSource.CreateCommand("""
            SELECT d.id, d.display_name, d.enrolled_at, d.last_seen_at, d.revoked_at, d.revocation_reason,
                   host(a.address),
                   EXISTS(SELECT 1 FROM sessions s WHERE s.device_id = d.id AND s.ended_at IS NULL)
            FROM devices d
            LEFT JOIN address_pool a ON a.reserved_by = d.id
            ORDER BY d.enrolled_at DESC
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            devices.Add(new DeviceRow(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetFieldValue<DateTimeOffset>(2),
                await reader.IsDBNullAsync(3, cancellationToken) ? null : reader.GetFieldValue<DateTimeOffset>(3),
                await reader.IsDBNullAsync(4, cancellationToken) ? null : reader.GetFieldValue<DateTimeOffset>(4),
                await reader.IsDBNullAsync(5, cancellationToken) ? null : reader.GetString(5),
                await reader.IsDBNullAsync(6, cancellationToken) ? null : reader.GetString(6),
                reader.GetBoolean(7)));
        }

        return devices;
    }

    private static async Task<ServerUpdateStatus> LoadServerUpdateStatusAsync(
        IConfiguration configuration, CancellationToken cancellationToken)
    {
        var path = configuration["Updater:StatePath"];
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new ServerUpdateStatus("Not installed", "Host updater has not been installed yet.");

        try
        {
            await using var stream = File.OpenRead(path);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = document.RootElement;
            var status = root.TryGetProperty("status", out var statusElement)
                ? statusElement.GetString() ?? "unknown"
                : "unknown";
            var message = root.TryGetProperty("message", out var messageElement)
                ? messageElement.GetString() ?? string.Empty
                : string.Empty;
            return new ServerUpdateStatus(status, message);
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return new ServerUpdateStatus("Unavailable", "Updater status cannot be read.");
        }
    }

    private static async Task<DateTimeOffset?> LoadNetworkPasswordUpdatedAtAsync(
        NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT password_updated_at FROM network_settings WHERE id = 1");
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is DateTimeOffset updatedAt ? updatedAt : null;
    }
    // ---- rendering helpers ----

    private sealed record ServerUpdateStatus(string Status, string Message);

    private sealed record DeviceRow(
        Guid DeviceId, string DisplayName, DateTimeOffset EnrolledAt,
        DateTimeOffset? LastSeenAt, DateTimeOffset? RevokedAt, string? RevocationReason,
        string? Address, bool SessionActive);


    private static string E(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

    private static string Fmt(DateTimeOffset? value) =>
        value is null ? "—" : value.Value.UtcDateTime.ToString("yyyy-MM-dd HH:mm");

    private static bool KeysMatch(string provided, string expected) =>
        provided.Length == expected.Length
        && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(provided), Encoding.UTF8.GetBytes(expected));

    private static IResult Page(string title, string body, int statusCode = StatusCodes.Status200OK) =>
        Results.Text($$"""
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>{{E(title)}}</title>
              <style>
                :root { color-scheme: dark; --bg:#090b10; --panel:#11151d; --panel2:#171d28; --line:#283243; --text:#edf2fa; --muted:#8d9aab; --blue:#68a7ff; --green:#42d392; --red:#ff667a; }
                * { box-sizing:border-box; }
                body { font-family:Inter,Segoe UI,system-ui,sans-serif; margin:0 auto; max-width:1440px; padding:32px clamp(16px,3vw,42px); color:var(--text); background:radial-gradient(ellipse at 12% 0%,#15243a 0,transparent 38%),var(--bg); min-height:100vh; }
                h1 { font-size:1.55rem; letter-spacing:.02em; margin:0 0 1.6rem; display:flex; align-items:center; gap:.7rem; }
                h1:before { content:""; width:9px; height:28px; border-radius:8px; background:var(--blue); box-shadow:0 0 22px #428fff88; }
                h2 { font-size:1.05rem; font-weight:650; margin:1.8rem 0 .8rem; color:#dce7f7; }
                p { line-height:1.5; }
                a { color:var(--blue); text-decoration:none; } a:hover { text-decoration:underline; }
                table { border-collapse:separate; border-spacing:0; width:100%; margin:1rem 0 2rem; background:var(--panel); border:1px solid var(--line); border-radius:14px; overflow:hidden; }
                th,td { border-bottom:1px solid var(--line); padding:.78rem .85rem; text-align:left; font-size:.88rem; }
                th { background:#151c27; color:#9eacc0; font-size:.75rem; font-weight:650; text-transform:uppercase; letter-spacing:.055em; white-space:nowrap; }
                tr:last-child td { border-bottom:0; } tbody tr:hover, tr[data-device]:hover { background:#182131; }
                code { color:#b8d5ff; background:#0b111b; padding:.25rem .4rem; border-radius:6px; }
                .banner { background:#2a2111; border:1px solid #735b28; color:#f8d995; border-radius:10px; padding:1rem; margin:1rem 0; }
                .ok { color:var(--green); font-weight:650; } .bad { color:var(--red); font-weight:650; } .offline,.muted { color:var(--muted); }
                .muted { font-size:.86rem; }
                button { color:#f5f8ff; background:#24354d; border:1px solid #38577e; border-radius:8px; padding:.52rem .85rem; font-weight:600; cursor:pointer; transition:background .15s,border-color .15s; }
                button:hover { background:#304b6d; border-color:#5a8bc5; } button:focus-visible,input:focus-visible { outline:2px solid var(--blue); outline-offset:2px; }
                .danger { background:#49212b; border-color:#793443; color:#ffdbe1; } .danger:hover { background:#612936; }
                form.inline { margin:.6rem 0 1.2rem; display:flex; flex-wrap:wrap; gap:.7rem; align-items:end; }
                label { color:#aab8ca; font-size:.83rem; display:grid; gap:.35rem; }
                input[type=password],input[type=number],.rename input { background:#0b1018; color:var(--text); border:1px solid #344155; border-radius:8px; padding:.58rem .7rem; max-width:18rem; }
                .rename { display:flex; gap:.45rem; align-items:center; min-width:220px; } .rename input { min-width:130px; width:100%; }
                .context-menu { position:fixed; z-index:9999; display:grid; min-width:190px; padding:.35rem; background:#111722; color:var(--text); border:1px solid #34445a; border-radius:10px; box-shadow:0 12px 36px #0009; }
                .context-menu button { text-align:left; border:0; background:transparent; padding:.65rem .75rem; cursor:pointer; border-radius:6px; } .context-menu button:hover { background:#24344a; }
                hr { border:0; border-top:1px solid var(--line); margin-top:2rem; }
                @media(max-width:850px) { body { padding:22px 12px; } table { display:block; overflow-x:auto; white-space:nowrap; } }
              </style>
            </head>
            <body>
              <h1>CSL VPN</h1>
              {{body}}
              <script src="/admin/ui/admin.js" defer></script>
              <hr>
            </body>
            </html>
            """, "text/html; charset=utf-8", statusCode: statusCode);

    private static string LoginForm(string? error) => $"""
        {(error is null ? string.Empty : $"<p class=\"bad\">{E(error)}</p>")}
        <form method="post" action="/admin/ui/login">
          <label>Admin key <input type="password" name="key" autofocus autocomplete="off"></label>
          <button type="submit">Sign in</button>
        </form>
        <p class="muted">Access is logged and rate-limited.</p>
        """;

    private static async Task SecurityHeadersAsync(HttpContext context, Func<Task> next)
    {
        context.Response.Headers.ContentSecurityPolicy =
            "default-src 'none'; style-src 'unsafe-inline'; script-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers.XFrameOptions = "DENY";
        context.Response.Headers.CacheControl = "no-store";
        await next();
    }
}
