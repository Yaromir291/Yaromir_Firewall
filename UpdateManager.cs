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
    public sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")]
        public string TagName { get; set; } = string.Empty;

        [JsonPropertyName("assets")]
        public GitHubAsset[] Assets { get; set; } = Array.Empty<GitHubAsset>();
    }

    public sealed class GitHubAsset
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("browser_download_url")]
        public string DownloadUrl { get; set; } = string.Empty;
    }

    public sealed class UpdateManager
    {
        private const string ReleaseApiUrl =
            "https://api.github.com/repos/Yaromir291/Yaromir_Firewall/releases/latest";

        public async Task CheckAndInstallUpdate(bool manual = false)
        {
            AppLog.Info($"GitHub updater: старт проверки (manual={manual}).");

            GitHubRelease? release;
            try
            {
                using var client = CreateHttpClient();
                string json = await client.GetStringAsync(ReleaseApiUrl).ConfigureAwait(true);
                release = JsonSerializer.Deserialize<GitHubRelease>(json);
            }
            catch (Exception ex)
            {
                AppLog.Error("Проверка обновлений GitHub", ex);
                if (manual) ShowError($"Не удалось связаться с GitHub:\n{ex.Message}");
                return;
            }

            if (release == null || string.IsNullOrWhiteSpace(release.TagName))
            {
                AppLog.Warn("GitHub updater: пустой ответ о релизе.");
                if (manual) ShowError("GitHub вернул пустой или некорректный ответ о релизе.");
                return;
            }

            Version localVersion = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0);
            string tag = release.TagName.Trim().TrimStart('v', 'V');
            if (!Version.TryParse(tag, out Version? remoteVersion))
            {
                AppLog.Warn($"GitHub updater: тег релиза не является версией: {release.TagName}");
                if (manual) ShowError($"Тег последнего релиза «{release.TagName}» не является версией.");
                return;
            }

            AppLog.Info($"GitHub updater: локальная {localVersion}, последняя {remoteVersion}, manual={manual}.");

            if (remoteVersion <= localVersion)
            {
                if (manual) ShowInfo($"У вас последняя версия {localVersion}.");
                return;
            }

            // Ищем боевой zip среди ЗАГРУЖЕННЫХ ассетов. Source-архивы исключаем по имени.
            GitHubAsset? asset = null;
            if (release.Assets != null)
            {
                asset = Array.Find(release.Assets, a => a != null
                    && a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    && a.Name.IndexOf("source", StringComparison.OrdinalIgnoreCase) < 0
                    && !string.IsNullOrWhiteSpace(a.DownloadUrl));
            }
            if (asset == null)
            {
                string msg = $"Вышла версия {remoteVersion}, но в релизе нет zip-архива с файлами программы " +
                             "(только исходники или установщики). Автообновление невозможно.";
                AppLog.Warn("GitHub updater: " + msg);
                ShowError(msg);
                return;
            }

            var result = MessageBox.Show(
                Application.Current?.MainWindow,
                $"Доступно обновление {remoteVersion}. Установить сейчас?",
                "Yaromir Firewall", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (result != MessageBoxResult.Yes) return;

            try
            {
                await DownloadAndApplyUpdate(asset.DownloadUrl).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                AppLog.Error("Установка обновления GitHub", ex);
                ShowError($"Не удалось скачать или распаковать обновление:\n{ex.Message}");
            }
        }

        private static void ShowError(string text) =>
            MessageBox.Show(Application.Current?.MainWindow, text, "Yaromir Firewall — обновление",
                MessageBoxButton.OK, MessageBoxImage.Error);

        private static void ShowInfo(string text) =>
            MessageBox.Show(Application.Current?.MainWindow, text, "Yaromir Firewall — обновление",
                MessageBoxButton.OK, MessageBoxImage.Information);

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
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
            int oldPid = Process.GetCurrentProcess().Id;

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
            string logPath = Path.Combine(Path.GetTempPath(), "yf_update_log.txt");
            string escapedLog = EscapePowerShellLiteral(logPath);

            // Сначала копируем поверх (не удаляя старое), ждём реальной смерти процесса по PID.
            string psScript = $@"
Start-Transcript -Path '{escapedLog}' -Append | Out-Null
Wait-Process -Id {oldPid} -Timeout 30 -ErrorAction SilentlyContinue
Copy-Item -Path '{escapedTempDir}\*' -Destination '{escapedAppDir}' -Recurse -Force
Start-Process -FilePath '{escapedExe}' -WorkingDirectory '{escapedAppDir}'
Stop-Transcript | Out-Null
Remove-Item -LiteralPath '{escapedTempDir}' -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath '{escapedTempZip}' -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath '{escapedPsPath}' -Force -ErrorAction SilentlyContinue
";

            // BOM обязателен: powershell.exe 5.1 читает .ps1 без BOM как ANSI(1251),
            // кириллица в путях превращается в кракозябры и Copy/Start уходят в никуда.
            File.WriteAllText(psPath, psScript, new System.Text.UTF8Encoding(true));

            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-ExecutionPolicy Bypass -WindowStyle Hidden -File \"{psPath}\"",
                CreateNoWindow = true,
                UseShellExecute = false
            });

            // Application — DispatcherObject: Shutdown только из UI-потока.
            // После ConfigureAwait(false) мы в пуле потоков, поэтому маршалим вызов
            // в UI-поток и ждём его выполнения (Invoke, не BeginInvoke).
            Application.Current.Dispatcher.Invoke(() => Application.Current.Shutdown());
        }

        private static string EscapePowerShellLiteral(string value) => value.Replace("'", "''");
    }
}