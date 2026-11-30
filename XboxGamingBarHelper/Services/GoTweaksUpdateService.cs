using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using NLog;

namespace XboxGamingBarHelper.Services
{
    /// <summary>
    /// Checks the GoTweaks GitHub releases feed for a newer version of the
    /// installed package, and optionally downloads + installs the signed
    /// .msixbundle via PowerShell's Add-AppxPackage (helper runs elevated
    /// so the child inherits admin, and AppX install requires it).
    ///
    /// Repo comes from <see cref="Shared.Constants.UpdateConstants"/>: this fork
    /// (dawnofwar911/GoTweaks), whose releases are signed with this install's
    /// certificate. Upstream bundles wouldn't install over it.
    ///
    /// Everything here is defensive — network issues, API rate limits, or
    /// asset-naming changes produce an empty/update-not-found result rather
    /// than throwing. The widget can always fall back to its manual
    /// "download from releases page" link.
    /// </summary>
    internal static class GoTweaksUpdateService
    {
        private const string RepoPath = Shared.Constants.UpdateConstants.RepoPath;
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
        private static readonly HttpClient _http = CreateHttpClient();

        private static GoTweaksUpdateResult _lastResult;
        public static GoTweaksUpdateResult LastResult => _lastResult;

        private static HttpClient CreateHttpClient()
        {
            try
            {
                System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
                System.Net.ServicePointManager.SecurityProtocol |= (System.Net.SecurityProtocolType)12288; // Tls13
            }
            catch { }
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            // GitHub API requires a UA header on every request.
            client.DefaultRequestHeaders.Add("User-Agent", "GoTweaks-UpdateCheck/1.0");
            client.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
            return client;
        }

        /// <summary>
        /// Fetches the latest published release from GitHub and compares its
        /// tag to the supplied <paramref name="currentVersion"/>. Returns a
        /// populated result with IsUpdateAvailable + DownloadUrl when newer,
        /// or IsUpdateAvailable=false when up to date / unreachable.
        /// </summary>
        public static async Task<GoTweaksUpdateResult> CheckAsync(string currentVersion)
        {
            var result = new GoTweaksUpdateResult
            {
                CurrentVersion = currentVersion ?? "",
            };
            try
            {
                string url = $"https://api.github.com/repos/{RepoPath}/releases/latest";
                using var response = await _http.GetAsync(url);
                if (!response.IsSuccessStatusCode)
                {
                    Logger.Info($"GoTweaks update check: GitHub returned HTTP {(int)response.StatusCode} — assuming up to date");
                    _lastResult = result;
                    return result;
                }
                string body = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    _lastResult = result;
                    return result;
                }

                string tag = root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString() : "";
                string name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                    ? n.GetString() : "";
                string htmlUrl = root.TryGetProperty("html_url", out var h) && h.ValueKind == JsonValueKind.String
                    ? h.GetString() : "";

                result.LatestVersion = NormaliseVersion(tag);
                result.LatestTag = tag ?? "";
                result.ReleaseName = string.IsNullOrWhiteSpace(name) ? tag : name;
                result.ReleasePageUrl = htmlUrl ?? "";

                // Find the first msixbundle asset — that's the sideload-install
                // artefact. Skip cer/appxsym/pfx/etc.
                if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assets.EnumerateArray())
                    {
                        if (asset.ValueKind != JsonValueKind.Object) continue;
                        var aname = asset.TryGetProperty("name", out var an) && an.ValueKind == JsonValueKind.String
                            ? an.GetString() ?? "" : "";
                        var aurl = asset.TryGetProperty("browser_download_url", out var au) && au.ValueKind == JsonValueKind.String
                            ? au.GetString() ?? "" : "";
                        if (aname.EndsWith(".msixbundle", StringComparison.OrdinalIgnoreCase))
                        {
                            result.DownloadUrl = aurl;
                            result.AssetName = aname;
                            break;
                        }
                    }
                }

                result.IsUpdateAvailable = IsNewer(result.LatestVersion, currentVersion);
                Logger.Info($"GoTweaks update check: current={currentVersion}, latest={result.LatestVersion}, update={result.IsUpdateAvailable}, asset={result.AssetName}");
            }
            catch (Exception ex)
            {
                Logger.Warn($"GoTweaks update check threw: {ex.Message}");
            }
            _lastResult = result;
            return result;
        }

        /// <summary>
        /// Downloads the msixbundle and launches `Add-AppxPackage` via
        /// PowerShell. Returns JSON the widget can display. Requires the
        /// msix signing cert to be trusted on the machine — if it isn't,
        /// the install fails cleanly and the user is pointed at the
        /// releases page.
        ///
        /// Hardened: the URL a pipe client sends is not trusted — only the
        /// asset URL from the helper's own last <see cref="CheckAsync"/> is
        /// used, and it must be a release asset of <see cref="RepoPath"/> on
        /// github.com (redirects only to *.githubusercontent.com). The bundle
        /// goes to an admin-only random folder and stays open deny-write until
        /// Add-AppxPackage has finished. Add-AppxPackage itself enforces the
        /// package signature (trusted cert matching the manifest Publisher);
        /// it is a per-user install, so it runs as the non-elevated user.
        /// </summary>
        public static async Task<string> InstallAsync(string downloadUrl)
        {
            string ownUrl = _lastResult?.DownloadUrl;
            if (string.IsNullOrWhiteSpace(ownUrl))
                return "{\"success\":false,\"message\":\"No download URL from GitHub release. Check for updates first.\"}";
            if (!string.IsNullOrWhiteSpace(downloadUrl)
                && !string.Equals(downloadUrl.Trim(), ownUrl, StringComparison.OrdinalIgnoreCase))
            {
                Logger.Warn($"GoTweaksUpdateService: ignoring client-supplied URL {downloadUrl}; using the checked release asset {ownUrl}");
            }

            if (!Uri.TryCreate(ownUrl, UriKind.Absolute, out Uri uri) || !IsAllowedReleaseAssetUrl(uri))
                return "{\"success\":false,\"message\":\"Release asset URL not allowed.\"}";

            string fileName = SecureInstaller.SanitizeFileName(System.IO.Path.GetFileName(uri.LocalPath), "gotweaks.msixbundle");
            if (!fileName.EndsWith(".msixbundle", StringComparison.OrdinalIgnoreCase))
                return "{\"success\":false,\"message\":\"Release asset is not an .msixbundle.\"}";

            SecureInstaller.HeldFile bundle;
            Logger.Info($"GoTweaksUpdateService: downloading {ownUrl}");
            try
            {
                bundle = await SecureInstaller.DownloadAndVerifyAsync(
                    uri, IsAllowedReleaseDownloadHost, fileName,
                    new SecureInstaller.Expectation(), TimeSpan.FromMinutes(10));
            }
            catch (Exception ex)
            {
                Logger.Warn($"GoTweaks download failed: {ex.Message}");
                return "{\"success\":false,\"message\":\"Download failed: " + ex.Message.Replace("\\", "/").Replace("\"", "'") + "\"}";
            }

            // Kick off the install via PowerShell. Add-AppxPackage blocks for
            // seconds, so run it detached — we report "launched" and the
            // widget will disappear on its own once the app is reinstalled.
            try
            {
                string powershell = System.IO.Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
                string psCommand = $"Add-AppxPackage -Path '{bundle.Path.Replace("'", "''")}' -ForceApplicationShutdown";
                string commandLine = $"\"{powershell}\" -NoProfile -ExecutionPolicy Bypass -Command \"{psCommand}\"";
                var started = new TaskCompletionSource<bool>();
                _ = Task.Run(() =>
                {
                    try
                    {
                        var result = UnelevatedLauncher.Start(powershell, commandLine, hideWindow: true,
                            waitMilliseconds: (int)TimeSpan.FromMinutes(10).TotalMilliseconds,
                            onStarted: () => started.TrySetResult(true));
                        started.TrySetResult(result.Started);
                        Logger.Info($"GoTweaks update install: started={result.Started}, exited={result.Exited}, exitCode={result.ExitCode}");
                    }
                    catch (Exception ex)
                    {
                        started.TrySetResult(false);
                        Logger.Warn($"GoTweaks update install threw: {ex.Message}");
                    }
                    finally
                    {
                        bundle.Dispose();
                    }
                });

                if (!await started.Task)
                {
                    return "{\"success\":false,\"message\":\"Install failed: could not start PowerShell as the user.\"}";
                }
                Logger.Info($"GoTweaks update install started via PowerShell for {bundle.Path}");
                return "{\"success\":true,\"message\":\"Installing update — the widget will reload when finished.\"}";
            }
            catch (Exception ex)
            {
                Logger.Warn($"GoTweaks install launch failed: {ex.Message}");
                return "{\"success\":false,\"message\":\"Install failed: " + ex.Message.Replace("\\", "/").Replace("\"", "'") + "\"}";
            }
        }

        /// <summary>
        /// True for a release-asset URL of <see cref="RepoPath"/>: https, default port, host
        /// exactly github.com, path /&lt;owner&gt;/&lt;repo&gt;/releases/download/... Anything a pipe
        /// client asks the elevated helper to download must pass this.
        /// </summary>
        internal static bool IsAllowedReleaseAssetUrl(Uri uri)
        {
            if (uri == null || !uri.IsAbsoluteUri) return false;
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort) return false;
            if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
            if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)) return false;
            return uri.AbsolutePath.StartsWith("/" + RepoPath + "/releases/download/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Hosts a GitHub release download may be served from after redirects: github.com
        /// itself or a *.githubusercontent.com CDN host (exact host or "." + domain suffix,
        /// so look-alikes such as evilgithub.com don't match).
        /// </summary>
        internal static bool IsAllowedReleaseDownloadHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            host = host.ToLowerInvariant();
            return host == "github.com" || host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
        }

        /// <summary>Strips the leading "v" GitHub tags often carry ("v0.3.2" → "0.3.2").</summary>
        private static string NormaliseVersion(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return "";
            var t = tag.Trim();
            if (t.Length > 1 && (t[0] == 'v' || t[0] == 'V')) t = t.Substring(1);
            return t;
        }

        /// <summary>
        /// Dotted-numeric compare; returns true if <paramref name="candidate"/>
        /// is strictly newer than <paramref name="current"/>. Anything
        /// unparsable falls back to a case-insensitive not-equal check so we
        /// don't offer an "update" that's just a rename.
        /// </summary>
        private static bool IsNewer(string candidate, string current)
        {
            if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(current)) return false;
            var c = ParseVersion(candidate);
            var i = ParseVersion(current);
            if (c == null || i == null)
                return !string.Equals(candidate, current, StringComparison.OrdinalIgnoreCase);
            int len = Math.Max(c.Length, i.Length);
            for (int k = 0; k < len; k++)
            {
                long a = k < c.Length ? c[k] : 0;
                long b = k < i.Length ? i[k] : 0;
                if (a > b) return true;
                if (a < b) return false;
            }
            return false;
        }

        private static long[] ParseVersion(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var parts = s.Split('.');
            var r = new long[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                var digits = new string(parts[i].TakeWhile(char.IsDigit).ToArray());
                if (digits.Length == 0) return null;
                if (!long.TryParse(digits, out r[i])) return null;
            }
            return r;
        }
    }

    internal sealed class GoTweaksUpdateResult
    {
        public bool IsUpdateAvailable { get; set; }
        public string CurrentVersion { get; set; } = "";
        public string LatestVersion { get; set; } = "";
        public string LatestTag { get; set; } = "";
        public string ReleaseName { get; set; } = "";
        public string ReleasePageUrl { get; set; } = "";
        public string DownloadUrl { get; set; } = "";
        public string AssetName { get; set; } = "";

        public string ToJson()
        {
            return JsonSerializer.Serialize(this, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            });
        }
    }
}
