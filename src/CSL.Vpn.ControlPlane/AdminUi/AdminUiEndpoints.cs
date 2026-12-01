using System.Net;
using System.Text;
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
        ui.MapPost("/devices/{deviceId:guid}/revoke", RevokeAsync)
            .AddEndpointFilter(AuthFilter).AddEndpointFilter(CsrfFilter);
        ui.MapPost("/devices/{deviceId:guid}/name", RenameAsync)
            .AddEndpointFilter(AuthFilter).AddEndpointFilter(CsrfFilter);
        ui.MapGet("/devices/{deviceId:guid}/rdp", DownloadRdpAsync).AddEndpointFilter(AuthFilter);
        ui.MapGet("/devices/{deviceId:guid}/logs", DeviceLogsAsync).AddEndpointFilter(AuthFilter);
        ui.MapGet("/admin.js", () => Results.Text(AdminScript, "application/javascript; charset=utf-8"));
    }

    // ---- handlers ----

    private static async Task<IResult> LoginAsync(HttpContext http, IConfiguration configuration)
    {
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
            return Page("CSL VPN — sign in", LoginForm("Invalid key."), StatusCodes.Status401Unauthorized);
        }

        var cookieValue = AdminUiAuth.IssueCookieValue(adminKey, DateTimeOffset.UtcNow);
        http.Response.Cookies.Append(AdminUiAuth.CookieName, cookieValue, new CookieOptions
        {
            HttpOnly = true,
            Secure = IsSecureRequest(http, configuration),
            SameSite = SameSiteMode.Strict,
            Expires = DateTimeOffset.UtcNow.Add(AdminUiAuth.SessionLifetime),
            Path = "/admin/ui",
        });
        return Results.Redirect("/admin/ui/");
    }

    private static IResult Logout(HttpContext http)
    {
        http.Response.Cookies.Delete(AdminUiAuth.CookieName, new CookieOptions { Path = "/admin/ui" });
        return Results.Redirect("/admin/ui/login");
    }

    private static async Task<IResult> DashboardAsync(
        HttpContext http, IConfiguration configuration, NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        return await RenderDashboardAsync(http, configuration, dataSource, null, cancellationToken);
    }

    private static async Task<IResult> SetNetworkPasswordAsync(
        HttpContext http, NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        var form = await http.Request.ReadFormAsync(cancellationToken);
        var password = form["networkPassword"].ToString();
        var confirmation = form["confirmPassword"].ToString();
        if (password.Length < 12 || password.Length > 256)
            return Results.BadRequest("Network password must contain 12–256 characters.");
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

        return Results.Redirect("/admin/ui/");
    }

    private static async Task<IResult> RevokeAsync(
        Guid deviceId, NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await DeviceMaintenance.RevokeDeviceAsync(dataSource, deviceId, cancellationToken);
        return Results.Redirect("/admin/ui/");
    }

    private static async Task<IResult> RenameAsync(
        Guid deviceId, HttpContext http, NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        var form = await http.Request.ReadFormAsync(cancellationToken);
        var name = form["displayName"].ToString().Trim();
        if (name.Length is 0 or > 100)
            return Results.BadRequest("Display name must contain 1–100 characters.");

        await using var command = dataSource.CreateCommand(
            "UPDATE devices SET display_name = @name WHERE id = @id AND revoked_at IS NULL");
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("id", deviceId);
        try
        {
            var changed = await command.ExecuteNonQueryAsync(cancellationToken);
            if (changed == 0) return Results.NotFound();
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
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
            var status = device.RevokedAt is not null ? "<span class=\"bad\">revoked</span>"
                : online ? "<span class=\"ok\">● Online</span>" : "<span class=\"offline\">● Offline</span>";
            var revoke = device.RevokedAt is null
                ? $"""
                    <form method="post" action="/admin/ui/devices/{device.DeviceId}/revoke" style="display:inline">
                      <input type="hidden" name="csrf" value="{csrf}">
                      <button class="danger" type="submit">Revoke</button>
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

            <h2>Network password</h2>
            <p class="muted">{passwordStatus}</p>
            <form method="post" action="/admin/ui/network-password" class="inline">
              <input type="hidden" name="csrf" value="{csrf}">
              <label>New password <input type="password" name="networkPassword" minlength="12" maxlength="256" required autocomplete="new-password"></label>
              <label>Confirm <input type="password" name="confirmPassword" minlength="12" maxlength="256" required autocomplete="new-password"></label>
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
            SELECT d.id, d.display_name, d.enrolled_at, d.last_seen_at, d.revoked_at,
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
                reader.GetBoolean(6)));
        }

        return devices;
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

    private sealed record DeviceRow(
        Guid DeviceId, string DisplayName, DateTimeOffset EnrolledAt,
        DateTimeOffset? LastSeenAt, DateTimeOffset? RevokedAt, string? Address, bool SessionActive);


    private static string E(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

    private static string Fmt(DateTimeOffset? value) =>
        value is null ? "—" : value.Value.UtcDateTime.ToString("yyyy-MM-dd HH:mm");

    private static bool IsSecureRequest(HttpContext http, IConfiguration configuration)
    {
        if (http.Request.IsHttps)
        {
            return true;
        }

        // TLS may terminate at the trusted Nginx Proxy Manager rather than
        // Kestrel. Trust X-Forwarded-Proto only when the direct peer is the
        // explicitly configured proxy; never let an arbitrary client suppress
        // the Secure cookie flag.
        var trustedProxyText = configuration["RateLimiting:TrustedProxyIp"];
        if (!IPAddress.TryParse(trustedProxyText, out var trustedProxy)
            || http.Connection.RemoteIpAddress is not { } remote
            || !remote.Equals(trustedProxy))
        {
            return false;
        }

        return string.Equals(
            http.Request.Headers["X-Forwarded-Proto"].ToString(),
            "https",
            StringComparison.OrdinalIgnoreCase);
    }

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
                body { font-family: system-ui, sans-serif; margin: 2rem auto; max-width: 960px; padding: 0 1rem; color: #1a1a1a; }
                table { border-collapse: collapse; width: 100%; margin: 1rem 0 2rem; }
                th, td { border: 1px solid #ccc; padding: .4rem .6rem; text-align: left; font-size: .9rem; }
                th { background: #f2f2f2; }
                .banner { background: #fff8dc; border: 1px solid #d4c76a; padding: 1rem; margin: 1rem 0; }
                .code { font-size: 1.2rem; letter-spacing: .05em; }
                .ok { color: #187a18; font-weight: 600; }
                .bad { color: #a01818; }
                .muted { color: #666; font-size: .85rem; }
                button { padding: .35rem .8rem; }
                .danger { background: #a01818; color: #fff; border: 0; cursor: pointer; }
                form.inline { margin: .5rem 0 1rem; }
                input[type=password], input[type=number], .rename input { padding: .35rem; max-width: 13rem; }
                .offline { color: #777; }
                .rename { display: flex; gap: .3rem; align-items: center; }
                .context-menu { position: fixed; z-index: 9999; display: grid; min-width: 170px; padding: .3rem; background: white; border: 1px solid #999; box-shadow: 0 4px 16px #0003; }
                .context-menu button { text-align: left; border: 0; background: transparent; padding: .55rem .7rem; cursor: pointer; }
                .context-menu button:hover { background: #eee; }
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
