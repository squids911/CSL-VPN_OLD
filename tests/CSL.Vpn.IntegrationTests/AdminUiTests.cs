using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using CslVpn.Shared.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace CSL.Vpn.IntegrationTests;

/// <summary>
/// The operator UI at /admin/ui: cookie login, CSRF enforcement, network
/// password configuration, device management and revocation — tested end to end.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class AdminUiTests(ApiFixture fixture)
{
    private static readonly Regex CsrfField =
        new("name=\"csrf\" value=\"([^\"]+)\"", RegexOptions.Compiled);

    [Fact]
    public async Task Full_ui_flow_login_set_network_password_and_manage_device()
    {
        using var client = fixture.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        using (var anonymous = await client.GetAsync("/admin/ui/"))
        {
            Assert.Equal(HttpStatusCode.Redirect, anonymous.StatusCode);
            Assert.Equal("/admin/ui/login", anonymous.Headers.Location?.ToString());
        }

        using (var wrong = await client.PostAsync("/admin/ui/login",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["key"] = "wrong" })))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
            Assert.False(wrong.Headers.Contains("Set-Cookie"));
        }

        string cookie;
        using (var login = await client.PostAsync("/admin/ui/login",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["key"] = ApiFixture.AdminKey })))
        {
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            var setCookie = login.Headers.GetValues("Set-Cookie").Single();
            Assert.False(setCookie.Contains("secure", StringComparison.OrdinalIgnoreCase));
            cookie = setCookie.Split(';')[0];
            Assert.StartsWith("csl_admin_ui=", cookie);
        }

        var dashboard = await GetStringAsync(client, "/admin/ui/", cookie);
        Assert.Contains("Devices", dashboard);
        Assert.Contains("Network password", dashboard);
        Assert.DoesNotContain("Enrollment codes", dashboard);
        var csrf = CsrfField.Match(dashboard).Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(csrf));

        const string networkPassword = "UI-test-network-password-2026!";
        using (var noCsrf = await client.SendAsync(WithCookie(
            new HttpRequestMessage(HttpMethod.Post, "/admin/ui/network-password")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["networkPassword"] = networkPassword,
                    ["confirmPassword"] = networkPassword,
                }),
            }, cookie)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        }

        using (var mismatch = await client.SendAsync(WithCookie(
            new HttpRequestMessage(HttpMethod.Post, "/admin/ui/network-password")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["csrf"] = csrf,
                    ["networkPassword"] = networkPassword,
                    ["confirmPassword"] = "not-the-same-password",
                }),
            }, cookie)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
        }

        using (var saved = await client.SendAsync(WithCookie(
            new HttpRequestMessage(HttpMethod.Post, "/admin/ui/network-password")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["csrf"] = csrf,
                    ["networkPassword"] = networkPassword,
                    ["confirmPassword"] = networkPassword,
                }),
            }, cookie)))
        {
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        }

        var deviceId = Guid.NewGuid();
        using (var wrongPassword = await client.PostAsJsonAsync(
            "/enroll", new EnrollRequest("incorrect-network-password", "ui-test", Guid.NewGuid())))
        {
            Assert.Equal(HttpStatusCode.Forbidden, wrongPassword.StatusCode);
        }

        var enrollResponse = await client.PostAsJsonAsync(
            "/enroll", new EnrollRequest(networkPassword, "ui-test", deviceId));
        enrollResponse.EnsureSuccessStatusCode();
        var enroll = await enrollResponse.Content.ReadFromJsonAsync<EnrollResponse>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(enroll);

        using (var onlineHeartbeat = new HttpRequestMessage(HttpMethod.Post, "/session/heartbeat"))
        {
            onlineHeartbeat.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", enroll.Credential);
            using var onlineHeartbeatResponse = await client.SendAsync(onlineHeartbeat);
            Assert.Equal(HttpStatusCode.OK, onlineHeartbeatResponse.StatusCode);
        }

        var dashboard2 = await GetStringAsync(client, "/admin/ui/", cookie);
        Assert.Contains("● Online", dashboard2);
        Assert.Contains(enroll.DeviceId.ToString(), dashboard2);
        Assert.Contains("data-rdp=", dashboard2);
        Assert.Contains("/admin/ui/admin.js", dashboard2);
        var csrf2 = CsrfField.Match(dashboard2).Groups[1].Value;

        using (var rename = await client.SendAsync(WithCookie(
            new HttpRequestMessage(HttpMethod.Post, $"/admin/ui/devices/{enroll.DeviceId}/name")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["csrf"] = csrf2,
                    ["displayName"] = "Renamed UI device",
                }),
            }, cookie)))
        {
            Assert.Equal(HttpStatusCode.Redirect, rename.StatusCode);
        }

        var renamedDashboard = await GetStringAsync(client, "/admin/ui/", cookie);
        Assert.Contains("Renamed UI device", renamedDashboard);
        var rdp = await client.SendAsync(WithCookie(
            new HttpRequestMessage(HttpMethod.Get, $"/admin/ui/devices/{enroll.DeviceId}/rdp"), cookie));
        Assert.Equal(HttpStatusCode.OK, rdp.StatusCode);
        Assert.Contains($"full address:s:{enroll.Address}", await rdp.Content.ReadAsStringAsync());

        var logs = await client.SendAsync(WithCookie(
            new HttpRequestMessage(HttpMethod.Get, $"/admin/ui/devices/{enroll.DeviceId}/logs"), cookie));
        Assert.Equal(HttpStatusCode.OK, logs.StatusCode);
        Assert.Contains("Connection logs", await logs.Content.ReadAsStringAsync());

        var csrfAfterRename = CsrfField.Match(renamedDashboard).Groups[1].Value;
        using (var revoke = await client.SendAsync(WithCookie(
            new HttpRequestMessage(HttpMethod.Post, $"/admin/ui/devices/{enroll.DeviceId}/revoke")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["csrf"] = csrfAfterRename }),
            }, cookie)))
        {
            Assert.Equal(HttpStatusCode.Redirect, revoke.StatusCode);
        }

        using var heartbeat = new HttpRequestMessage(HttpMethod.Post, "/session/heartbeat");
        heartbeat.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", enroll.Credential);
        using var heartbeatResponse = await client.SendAsync(heartbeat);
        Assert.Equal(HttpStatusCode.Unauthorized, heartbeatResponse.StatusCode);

        var separator = cookie.IndexOf('.', StringComparison.Ordinal);
        Assert.True(separator > 0 && separator + 1 < cookie.Length);
        var signatureIndex = separator + 1;
        var replacement = cookie[signatureIndex] == 'A' ? 'B' : 'A';
        var tamperedCookie = cookie[..signatureIndex] + replacement + cookie[(signatureIndex + 1)..];
        using var tampered = await client.SendAsync(
            WithCookie(new HttpRequestMessage(HttpMethod.Get, "/admin/ui/"), tamperedCookie));
        Assert.Equal(HttpStatusCode.Redirect, tampered.StatusCode);
    }

    [Fact]
    public async Task Login_over_https_sets_secure_cookie()
    {
        using var client = fixture.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("https://localhost/admin/ui/login"))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["key"] = ApiFixture.AdminKey }),
        };
        using var login = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var setCookie = login.Headers.GetValues("Set-Cookie").Single();
        Assert.True(setCookie.Contains("secure", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Login_behind_trusted_https_proxy_sets_secure_cookie()
    {
        using var client = fixture.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/ui/login")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["key"] = ApiFixture.AdminKey }),
        };
        request.Headers.Add("X-Forwarded-Proto", "https");
        using var login = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var setCookie = login.Headers.GetValues("Set-Cookie").Single();
        Assert.True(setCookie.Contains("secure", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Login_is_rate_limited()
    {
        using var isolatedFactory = fixture.WithWebHostBuilder(_ => { });
        using var client = isolatedFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        var tooMany = 0;
        for (var attempt = 0; attempt < 11; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/ui/login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["key"] = "wrong" }),
            };
            using var response = await client.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                tooMany++;
            }
        }

        Assert.Equal(1, tooMany);
    }

    private static HttpRequestMessage WithCookie(HttpRequestMessage request, string cookie)
    {
        request.Headers.Add("Cookie", cookie);
        return request;
    }

    private static async Task<string> GetStringAsync(HttpClient client, string path, string cookie)
    {
        using var response = await client.SendAsync(WithCookie(new HttpRequestMessage(HttpMethod.Get, path), cookie));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }
}
