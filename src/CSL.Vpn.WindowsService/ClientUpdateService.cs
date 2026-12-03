using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace CSL.Vpn.WindowsService;

/// <summary>
/// Checks public GitHub Releases weekly and installs verified newer client
/// packages silently as LocalSystem. A protected local pipe exposes a manual
/// "check now" action to the interactive tray.
/// </summary>
public sealed class ClientUpdateService(
    IHttpClientFactory httpClientFactory,
    ILogger<ClientUpdateService> logger,
    IConfiguration configuration) : BackgroundService
{
    private const string Repository = "squids911/CSL-VPN";
    private const string PipeName = "CSL.Vpn.Updates";
    private static readonly TimeSpan CheckInterval = TimeSpan.FromDays(7);
    private static readonly TimeSpan PollInterval = TimeSpan.FromHours(6);
    private readonly SemaphoreSlim _checkLock = new(1, 1);

    private string DataDirectory =>
        configuration["ControlPlane:DataDirectory"] ?? @"C:\ProgramData\CSL VPN";

    private string LastCheckPath => Path.Combine(DataDirectory, "updates", "last-check.txt");
    private string StatusPath => Path.Combine(DataDirectory, "updates", "status.json");
    private string CurrentVersionPath => Path.Combine(AppContext.BaseDirectory, "version.txt");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LastCheckPath)!);
        MarkCompletedUpdateIfNeeded();
        var commandListener = ListenForManualChecksAsync(stoppingToken);

        // First-run checks shortly after service startup; subsequent checks are
        // persisted and occur no more often than once every seven days.
        if (IsCheckDue())
        {
            await CheckAndInstallAsync(stoppingToken);
        }

        using var timer = new PeriodicTimer(PollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                if (IsCheckDue())
                {
                    await CheckAndInstallAsync(stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        await commandListener;
    }

    private bool IsCheckDue()
    {
        if (!File.Exists(LastCheckPath)) return true;
        return !DateTimeOffset.TryParse(File.ReadAllText(LastCheckPath), out var last)
            || DateTimeOffset.UtcNow - last >= CheckInterval;
    }

    private async Task ListenForManualChecksAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var security = new PipeSecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.AddAccessRule(new PipeAccessRule(
                    new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                    PipeAccessRights.FullControl, AccessControlType.Deny));
                security.AddAccessRule(new PipeAccessRule(
                    new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    PipeAccessRights.FullControl, AccessControlType.Allow));
                security.AddAccessRule(new PipeAccessRule(
                    new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                    PipeAccessRights.ReadWrite, AccessControlType.Allow));

                await using var pipe = NamedPipeServerStreamAcl.Create(
                    PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous, 0, 0, security);
                await pipe.WaitForConnectionAsync(cancellationToken);
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
                var command = await reader.ReadLineAsync(cancellationToken);
                if (string.Equals(command, "check", StringComparison.Ordinal))
                {
                    _ = Task.Run(() => CheckAndInstallAsync(cancellationToken), cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "The client update command pipe failed; it will retry.");
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }
    }

    private async Task CheckAndInstallAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!await _checkLock.WaitAsync(0, cancellationToken)) return;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            WriteStatus("checking", "Checking GitHub Releases...");
            Directory.CreateDirectory(Path.GetDirectoryName(LastCheckPath)!);
            var http = httpClientFactory.CreateClient("github-updates");
            using var releaseResponse = await http.GetAsync(
                $"https://api.github.com/repos/{Repository}/releases/latest",
                HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (releaseResponse.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                File.WriteAllText(LastCheckPath, DateTimeOffset.UtcNow.ToString("O"));
                WriteStatus("current", "No stable GitHub Release has been published yet.");
                return;
            }
            releaseResponse.EnsureSuccessStatusCode();

            using var release = await JsonDocument.ParseAsync(
                await releaseResponse.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            var root = release.RootElement;
            var tag = root.GetProperty("tag_name").GetString() ?? string.Empty;
            var releaseVersion = tag.TrimStart('v', 'V');
            var currentVersion = File.Exists(CurrentVersionPath)
                ? File.ReadAllText(CurrentVersionPath).Trim().TrimStart('v', 'V')
                : "0.0.0";
            if (!Version.TryParse(NumericVersion(releaseVersion), out var latest)
                || !Version.TryParse(NumericVersion(currentVersion), out var installed))
            {
                WriteStatus("error", "GitHub release version is not a valid semantic version.");
                return;
            }

            if (latest <= installed)
            {
                File.WriteAllText(LastCheckPath, DateTimeOffset.UtcNow.ToString("O"));
                WriteStatus("current", $"Client is up to date ({currentVersion}).");
                return;
            }

            var installerName = $"CSL-VPN-Setup-{releaseVersion}.exe";
            var assets = root.GetProperty("assets").EnumerateArray().ToArray();
            string? FindAssetUrl(string name)
            {
                foreach (var asset in assets)
                {
                    if (string.Equals(asset.GetProperty("name").GetString(), name, StringComparison.Ordinal))
                        return asset.GetProperty("browser_download_url").GetString();
                }
                return null;
            }
            var installerUrl = FindAssetUrl(installerName);
            var checksumUrl = FindAssetUrl("SHA256SUMS.txt");
            if (string.IsNullOrWhiteSpace(installerUrl) || string.IsNullOrWhiteSpace(checksumUrl))
            {
                WriteStatus("error", $"Release {tag} is missing the installer or SHA256SUMS.txt.");
                return;
            }

            WriteStatus("downloading", $"Downloading CSL VPN {releaseVersion}...");
            var updateDirectory = Path.Combine(DataDirectory, "updates");
            Directory.CreateDirectory(updateDirectory);
            var installerPath = Path.Combine(updateDirectory, installerName);
            var checksumPath = Path.Combine(updateDirectory, "SHA256SUMS.txt");
            await DownloadAsync(http, checksumUrl, checksumPath, cancellationToken);
            await DownloadAsync(http, installerUrl, installerPath, cancellationToken);

            var checksumLine = File.ReadLines(checksumPath).FirstOrDefault(line =>
                line.TrimEnd().EndsWith(installerName, StringComparison.Ordinal));
            var expectedHash = checksumLine?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (expectedHash is not { Length: 64 } || !expectedHash.All(Uri.IsHexDigit))
            {
                File.Delete(installerPath);
                WriteStatus("error", "The release checksum entry is missing or malformed.");
                return;
            }

            await using var installerStream = File.OpenRead(installerPath);
            var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(installerStream, cancellationToken)).ToLowerInvariant();
            if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(actualHash),
                Encoding.ASCII.GetBytes(expectedHash.ToLowerInvariant())))
            {
                File.Delete(installerPath);
                WriteStatus("error", "Installer SHA-256 verification failed; update was not started.");
                return;
            }

            // SHA-256 proves the download matches the release metadata, but not
            // that the release itself is genuine. When an Authenticode signer is
            // pinned, require a valid signature from that subject before running
            // anything as LocalSystem. Until a CSL code-signing certificate
            // exists (Updater:PinnedSignerSubject empty), an update is only
            // downloaded, verified and reported; it is never installed silently.
            var pinnedSigner = configuration["Updater:PinnedSignerSubject"];
            if (!string.IsNullOrWhiteSpace(pinnedSigner))
            {
                var signerSubject = WindowsExecutableSignature.GetSignerSubject(installerPath);
                if (signerSubject is null)
                {
                    File.Delete(installerPath);
                    WriteStatus("error", "Installer is not Authenticode-signed; update was not started.");
                    return;
                }

                if (!string.Equals(signerSubject, pinnedSigner, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(installerPath);
                    WriteStatus("error", "Installer signer does not match the pinned CSL certificate; update was not started.");
                    return;
                }
            }
            else
            {
                // Hash-only mode. Do not run unsigned code silently as
                // LocalSystem; surface the download for a manual, audited install.
                File.WriteAllText(LastCheckPath, DateTimeOffset.UtcNow.ToString("O"));
                WriteStatus(
                    "manual",
                    $"CSL VPN {releaseVersion} was downloaded and SHA-256 verified but is not Authenticode-signed. " +
                    $"Install it manually from {installerPath} after reviewing the release.",
                    releaseVersion);
                return;
            }

            WriteStatus("installing", $"Verified CSL VPN {releaseVersion}; starting silent update.", releaseVersion);
            var start = new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = updateDirectory,
            };
            Process.Start(start);
            File.WriteAllText(LastCheckPath, DateTimeOffset.UtcNow.ToString("O"));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Client update check failed.");
            WriteStatus("error", "Update check failed. The current VPN connection was left unchanged.");
        }
        finally
        {
            _checkLock.Release();
        }
    }

    private static string NumericVersion(string value)
    {
        var separator = value.IndexOfAny(['-', '+']);
        return separator >= 0 ? value[..separator] : value;
    }

    private static async Task DownloadAsync(HttpClient http, string url, string path, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await input.CopyToAsync(output, cancellationToken);
    }

    private void MarkCompletedUpdateIfNeeded()
    {
        try
        {
            if (!File.Exists(StatusPath) || !File.Exists(CurrentVersionPath)) return;
            using var document = JsonDocument.Parse(File.ReadAllText(StatusPath));
            var root = document.RootElement;
            if (!root.TryGetProperty("status", out var status) || status.GetString() != "installing"
                || !root.TryGetProperty("targetVersion", out var target)) return;
            var targetVersion = target.GetString();
            var installedVersion = File.ReadAllText(CurrentVersionPath).Trim();
            if (targetVersion is not null
                && Version.TryParse(NumericVersion(targetVersion), out var targetParsed)
                && Version.TryParse(NumericVersion(installedVersion), out var installedParsed)
                && installedParsed >= targetParsed)
            {
                WriteStatus("current", $"Updated successfully to {installedVersion}.");
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not reconcile the previous client update result.");
        }
    }

    private void WriteStatus(string status, string message, string? targetVersion = null)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatusPath)!);
            var json = JsonSerializer.Serialize(new
            {
                status,
                message,
                targetVersion,
                updatedAtUtc = DateTimeOffset.UtcNow,
            });
            File.WriteAllText(StatusPath, json);
            logger.LogInformation("Client updater: {Status}: {Message}", status, message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not write client update status.");
        }
    }
}
