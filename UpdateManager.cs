using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using System.Windows;

namespace Yaromir_Firewall_FINAL1
{
    // Модели для парсинга JSON от GitHub API.
    public sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")]
        public string TagName { get; set; } = string.Empty;

        [JsonPropertyName("assets")]
        public GitHubAsset[] Assets { get; set; } = Array.Empty<GitHubAsset>();
    }

    public sealed class GitHubAsset
    {
        [JsonPropertyName("browser_download_url")]
        public string DownloadUrl { get; set; } = string.Empty;
    }

    public sealed class UpdateManager
    {
        private const string ReleaseApiUrl =
            "https://api.github.com/repos/Yaromir291/Yaromir_Firewall/releases/latest";

        public async Task CheckAndInstallUpdate()
        {
            try
            {
                using var client = CreateHttpClient();
                string json = await client.GetStringAsync(ReleaseApiUrl).ConfigureAwait(true);
                var release = JsonSerializer.Deserialize<GitHubRelease>(json);

                if (release == null || string.IsNullOrWhiteSpace(release.TagName) ||
                    release.Assets == null || release.Assets.Length == 0)
                    return;

                Version localVersion = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0);
                string tag = release.TagName.Trim().TrimStart('v', 'V');
                if (!Version.TryParse(tag, out Version? remoteVersion))
                {
                    AppLog.Warn($"GitHub updater: тег релиза не является версией: {release.TagName}");
                    return;
                }

                AppLog.Info($"GitHub updater: локальная версия {localVersion}, последняя версия {remoteVersion}.");

                if (remoteVersion <= localVersion)
                    return;

                var asset = Array.Find(release.Assets, item =>
                item != null &&
                item.DownloadUrl.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
                if (asset == null)
                {
                AppLog.Warn("GitHub updater: в релизе нет zip-ассета.");
                return;
                }

                var result = MessageBox.Show(
                    $"Доступно обновление {remoteVersion}. Установить сейчас?",
                    "Yaromir Firewall",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);

                if (result == MessageBoxResult.Yes)
                    await DownloadAndApplyUpdate(asset.DownloadUrl).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                // Проверка обновлений не должна мешать запуску firewall-приложения.
                AppLog.Error("Проверка обновлений GitHub", ex);
            }
        }

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(20)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Yaromir-Firewall-Updater");
            return client;
        }

        private async Task DownloadAndApplyUpdate(string downloadUrl)
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "YaromirFirewall_Update");
            string tempZip = Path.Combine(Path.GetTempPath(), "YF_update.zip");
            string appDir = AppDomain.CurrentDomain.BaseDirectory;
            string currentExe = Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;
            string currentExeName = Path.GetFileName(currentExe);

            if (string.IsNullOrWhiteSpace(currentExeName))
            {
                AppLog.Warn("GitHub updater: не удалось определить имя текущего exe.");
                return;
            }

            string appDirSafe = appDir.TrimEnd('\\');

            using (var client = CreateHttpClient())
            using (var stream = await client.GetStreamAsync(downloadUrl).ConfigureAwait(false))
            using (var file = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await stream.CopyToAsync(file).ConfigureAwait(false);
            }

            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
            ZipFile.ExtractToDirectory(tempZip, tempDir);

            string psPath = Path.Combine(Path.GetTempPath(), "update_yf.ps1");
            string escapedAppDir = EscapePowerShellLiteral(appDirSafe);
            string escapedTempDir = EscapePowerShellLiteral(tempDir);
            string escapedExe = EscapePowerShellLiteral(Path.Combine(appDirSafe, currentExeName));
            string escapedPsPath = EscapePowerShellLiteral(psPath);
            string escapedTempZip = EscapePowerShellLiteral(tempZip);

            int oldPid = Process.GetCurrentProcess().Id; // PID текущего, ещё живого процесса
            
            string psScript = $@"
Wait-Process -Id {oldPid} -Timeout 30 -ErrorAction SilentlyContinue
Copy-Item -Path '{escapedTempDir}\*' -Destination '{escapedAppDir}' -Recurse -Force
Start-Process -FilePath '{escapedExe}' -WorkingDirectory '{escapedAppDir}'
Remove-Item -LiteralPath '{escapedTempDir}' -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath '{escapedTempZip}' -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath '{escapedPsPath}' -Force -ErrorAction SilentlyContinue
";

            File.WriteAllText(psPath, psScript);
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-ExecutionPolicy Bypass -WindowStyle Hidden -File \"{psPath}\"",
                CreateNoWindow = true,
                UseShellExecute = false
            });

            Application.Current.Shutdown();
        }

        private static string EscapePowerShellLiteral(string value) => value.Replace("'", "''");
    }
}
