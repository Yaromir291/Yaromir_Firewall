using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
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

    /// <summary>
    /// Автообновление с GitHub.
    ///
    /// Что защищено (раньше любой сбой в этой цепочке оставлял программу сломанной):
    ///   1. До скачивания проверяем, что PowerShell вообще способен выполнить наш скрипт:
    ///      версия 5+, полный языковой режим, политика выполнения. Нет — приложение не трогаем.
    ///   2. Архив проверяется ДО закрытия программы: есть ли в нём наш exe и новее ли он текущего
    ///      (иначе обновление зацикливалось бы или ставило старое поверх нового).
    ///   3. Скрипт обновления делает бэкап каждого заменяемого файла и при ЛЮБОЙ ошибке
    ///      откатывает всё назад — раньше файлы копировались поверх без отката, и сбой посреди
    ///      копирования оставлял смесь старых и новых файлов.
    ///   4. Если старая версия не закрылась за 30 с, файлы не трогаются вообще (раньше копирование
    ///      шло поверх запущенного exe).
    ///   5. Результат неудачи сохраняется и показывается пользователю при следующем запуске.
    ///   6. Два одновременных запуска проверки (старт + кнопка в настройках) исключены.
    /// </summary>
    public sealed class UpdateManager
    {
        private const string ReleaseApiUrl =
            "https://api.github.com/repos/Yaromir291/Yaromir_Firewall/releases/latest";

        private const string ReleasesPageUrl =
            "https://github.com/Yaromir291/Yaromir_Firewall/releases/latest";

        private const long MaxDownloadBytes = 300L * 1024 * 1024;
        private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan PowerShellProbeTimeout = TimeSpan.FromSeconds(15);

        // 0 = свободно, 1 = проверка/установка уже идёт.
        private static int _busy;

        // Рядом с логом приложения: общая папка, доступна и обычной, и повышенной копии.
        private static readonly string DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Yaromir_Firewall");

        private static readonly string UpdateResultFile = Path.Combine(DataDir, "update_result.txt");
        private static readonly string UpdateLogFile = Path.Combine(DataDir, "update_log.txt");

        public async Task CheckAndInstallUpdate(bool manual = false)
        {
            if (Interlocked.Exchange(ref _busy, 1) == 1)
            {
                AppLog.Info("GitHub updater: проверка уже выполняется — повторный запуск пропущен.");
                if (manual) ShowInfo("Проверка обновлений уже выполняется.");
                return;
            }

            try
            {
                await CheckCoreAsync(manual).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                // Метод часто запускается «выстрелил и забыл» (_ = ...): необработанное здесь
                // исключение пропало бы незамеченным, а при ручной проверке пользователь
                // остался бы без ответа.
                AppLog.Error("Обновление: непредвиденная ошибка", ex);
                if (manual) ShowError($"Непредвиденная ошибка при обновлении:\n{ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
            }
        }

        private async Task CheckCoreAsync(bool manual)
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

            Version localVersion = Normalize(Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0));

            // Тег вида "v2.4", "2.4.1" или "2.4.1-beta": берём числовую часть до суффикса.
            string tag = release.TagName.Trim().TrimStart('v', 'V').Split('-', '+')[0];
            if (!Version.TryParse(tag, out Version? parsed))
            {
                AppLog.Warn($"GitHub updater: тег релиза не является версией: {release.TagName}");
                if (manual) ShowError($"Тег последнего релиза «{release.TagName}» не является версией.");
                return;
            }

            // Приводим к четырём компонентам: у Version("2.4") Revision = -1, и такая версия
            // «меньше» 2.4.0.0 — сравнение без нормализации даёт неверный результат на границах.
            Version remoteVersion = Normalize(parsed);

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
                ShowError(msg + $"\n\nСкачайте обновление вручную:\n{ReleasesPageUrl}");
                return;
            }

            if (!IsTrustedDownloadUrl(asset.DownloadUrl))
            {
                AppLog.Warn($"GitHub updater: ссылка на архив не с github.com — отказ: {asset.DownloadUrl}");
                ShowError("Ссылка на архив обновления выглядит подозрительно (не GitHub). Обновление отменено.");
                return;
            }

            var result = MessageBox.Show(
                Owner(),
                $"Доступно обновление {remoteVersion}. Установить сейчас?",
                "Yaromir Firewall", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (result != MessageBoxResult.Yes) return;

            try
            {
                await DownloadAndApplyUpdate(asset.DownloadUrl, remoteVersion, localVersion).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                AppLog.Error("Установка обновления GitHub", ex);
                ShowError($"Обновление не установлено, программа осталась на версии {localVersion}.\n\n" +
                          $"{ex.Message}\n\nСкачайте обновление вручную:\n{ReleasesPageUrl}");
            }
        }

        // ===================== установка =====================

        private async Task DownloadAndApplyUpdate(string downloadUrl, Version remoteVersion, Version localVersion)
        {
            string appDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            string currentExe;
            using (var self = Process.GetCurrentProcess())
                currentExe = self.MainModule?.FileName ?? string.Empty;
            string currentExeName = Path.GetFileName(currentExe);
            int oldPid = Environment.ProcessId;

            if (string.IsNullOrWhiteSpace(currentExeName))
                throw new InvalidOperationException("Не удалось определить имя запущенного exe.");

            // ШАГ 1. PowerShell способен выполнить наш скрипт? Узнаём ДО любых изменений.
            string psExe = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var probe = await ProbePowerShellAsync(psExe).ConfigureAwait(true);
            if (!probe.Ok)
                throw new InvalidOperationException(
                    $"Автообновление невозможно: {probe.Reason}. Приложение не изменялось.");

            string stamp = Guid.NewGuid().ToString("N").Substring(0, 8);
            string zipPath = Path.Combine(Path.GetTempPath(), $"YF_update_{stamp}.zip");
            string extractDir = Path.Combine(Path.GetTempPath(), $"YaromirFirewall_Update_{stamp}");
            string backupDir = Path.Combine(Path.GetTempPath(), $"YaromirFirewall_Backup_{stamp}");
            string psPath = Path.Combine(Path.GetTempPath(), $"update_yf_{stamp}.ps1");

            string payloadRoot;
            try
            {
                // ШАГ 2. Скачивание с общим таймаутом и ограничением размера.
                await DownloadFileAsync(downloadUrl, zipPath).ConfigureAwait(true);

                // ШАГ 3. Распаковка и проверка содержимого — программа ещё работает.
                ZipFile.ExtractToDirectory(zipPath, extractDir);
                payloadRoot = LocatePayload(extractDir, currentExeName, localVersion, remoteVersion);
            }
            catch
            {
                TryDeleteDir(extractDir);
                TryDeleteFile(zipPath);
                throw;
            }

            // ШАГ 4. Сохраняем состояние интерфейса (тема, язык, списки) ДО закрытия:
            // оно живёт в settings.json и не должно зависеть от исхода обновления.
            try { SettingsManager.Instance.Save(); }
            catch (Exception ex) { AppLog.Error("Сохранение настроек перед обновлением", ex); }

            try
            {
                Directory.CreateDirectory(DataDir);

                string script = UpdateScriptTemplate
                    .Replace("@@LOG@@", Esc(UpdateLogFile))
                    .Replace("@@RESULT@@", Esc(UpdateResultFile))
                    .Replace("@@APPDIR@@", Esc(appDir))
                    .Replace("@@STAGING@@", Esc(payloadRoot))
                    .Replace("@@EXTRACT@@", Esc(extractDir))
                    .Replace("@@BACKUP@@", Esc(backupDir))
                    .Replace("@@EXE@@", Esc(Path.Combine(appDir, currentExeName)))
                    .Replace("@@ZIP@@", Esc(zipPath))
                    .Replace("@@SCRIPT@@", Esc(psPath))
                    .Replace("@@PID@@", oldPid.ToString());

                // BOM обязателен: powershell.exe 5.1 читает .ps1 без BOM как ANSI(1251),
                // кириллица в путях превращается в кракозябры и Copy/Start уходят в никуда.
                File.WriteAllText(psPath, script, new UTF8Encoding(true));

                var psi = new ProcessStartInfo
                {
                    // Полный путь к системному powershell.exe: поиск по имени шёл бы в том числе
                    // по папке приложения, а мы работаем с правами администратора.
                    FileName = psExe,
                    Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{psPath}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetTempPath()
                };

                using var ps = Process.Start(psi);
                if (ps == null)
                    throw new InvalidOperationException("Не удалось запустить PowerShell.");

                // Скрипт сам ждёт нашего выхода, так что в первые секунды он обязан работать.
                // Если он умер сразу (политика, антивирус, битый путь) — закрываться НЕЛЬЗЯ:
                // иначе программа исчезнет, а обновление не произойдёт.
                await Task.Delay(1500).ConfigureAwait(true);
                if (ps.HasExited)
                    throw new InvalidOperationException(
                        $"Скрипт обновления завершился сразу (код {ps.ExitCode}). Программа не закрыта.");
            }
            catch
            {
                TryDeleteDir(extractDir);
                TryDeleteFile(zipPath);
                TryDeleteFile(psPath);
                throw;
            }

            AppLog.Info($"GitHub updater: скрипт обновления запущен, закрываемся для установки {remoteVersion}.");

            // Application — DispatcherObject: Shutdown только из UI-потока.
            // AllowExit: иначе Window_Closing главного окна отменит закрытие (свернёт в трей),
            // процесс не завершится, и скрипт упрётся в свои 30 секунд ожидания.
            var app = Application.Current;
            app.Dispatcher.Invoke(() =>
            {
                if (app.MainWindow is MainWindow mw)
                    mw.AllowExit = true;
                app.Shutdown();
            });
        }

        /// <summary>
        /// Находит корень с файлами программы внутри распакованного архива и проверяет его:
        /// есть ли наш exe и действительно ли он новее текущего.
        /// </summary>
        private static string LocatePayload(string extractDir, string currentExeName, Version localVersion, Version remoteVersion)
        {
            string root = extractDir;

            // Архив мог быть собран с общей папкой внутри: Update.zip → Yaromir_Firewall\...
            var rootFiles = Directory.GetFiles(root);
            var rootDirs = Directory.GetDirectories(root);
            if (rootFiles.Length == 0 && rootDirs.Length == 1)
                root = rootDirs[0];

            string newExe = Path.Combine(root, currentExeName);
            if (!File.Exists(newExe))
            {
                // Имя exe в архиве может отличаться (например, Yaromir.Firewall.exe). Если он
                // единственный — переименовываем под имя запущенного: иначе новые файлы легли бы
                // рядом, а запустилась бы старая версия и снова предложила обновиться.
                var exes = Directory.GetFiles(root, "*.exe", SearchOption.TopDirectoryOnly);
                if (exes.Length != 1)
                    throw new InvalidDataException(
                        $"В архиве нет {currentExeName} (найдено exe-файлов: {exes.Length}).");

                File.Move(exes[0], newExe);
                AppLog.Info($"GitHub updater: {Path.GetFileName(exes[0])} из архива переименован в {currentExeName}.");
            }

            var info = FileVersionInfo.GetVersionInfo(newExe);
            var payloadVersion = new Version(
                Math.Max(0, info.FileMajorPart), Math.Max(0, info.FileMinorPart),
                Math.Max(0, info.FileBuildPart), Math.Max(0, info.FilePrivatePart));

            AppLog.Info($"GitHub updater: версия exe в архиве {payloadVersion}, заявлена {remoteVersion}, у нас {localVersion}.");

            if (payloadVersion <= localVersion)
                throw new InvalidDataException(
                    $"В архиве версия {payloadVersion}, а у вас уже {localVersion}: ставить нечего " +
                    "(иначе программа бесконечно предлагала бы одно и то же обновление).");

            if (payloadVersion < remoteVersion)
                AppLog.Warn($"GitHub updater: exe в архиве ({payloadVersion}) старше заявленного релиза ({remoteVersion}), но новее установленного — продолжаем.");

            return root;
        }

        private static async Task DownloadFileAsync(string url, string destination)
        {
            using var cts = new CancellationTokenSource(DownloadTimeout);
            using var client = CreateHttpClient();
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(true);
            response.EnsureSuccessStatusCode();

            long? declared = response.Content.Headers.ContentLength;
            if (declared.HasValue && declared.Value > MaxDownloadBytes)
                throw new InvalidDataException($"Архив слишком большой ({declared.Value / 1024 / 1024} МБ).");

            using var source = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(true);
            using var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);

            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cts.Token).ConfigureAwait(true)) > 0)
            {
                total += read;
                if (total > MaxDownloadBytes)
                    throw new InvalidDataException("Архив превысил допустимый размер.");
                await file.WriteAsync(buffer.AsMemory(0, read), cts.Token).ConfigureAwait(true);
            }

            if (total == 0)
                throw new InvalidDataException("Скачан пустой файл.");

            AppLog.Info($"GitHub updater: скачано {total / 1024} КБ.");
        }

        // ===================== проверка PowerShell =====================

        private static async Task<(bool Ok, string Reason)> ProbePowerShellAsync(string psExe)
        {
            if (!File.Exists(psExe))
                return (false, $"не найден {psExe}");

            string probe = Path.Combine(Path.GetTempPath(), $"yf_probe_{Guid.NewGuid():N}.ps1");
            try
            {
                // Проверяем ровно то, на чём держится обновление: запуск .ps1-файла (политика
                // выполнения), версию и языковой режим (в ограниченном режиме не работают
                // вызовы методов .NET, которые использует скрипт).
                File.WriteAllText(probe,
                    "Write-Output ('YFPROBE|' + $PSVersionTable.PSVersion.Major + '|' + $ExecutionContext.SessionState.LanguageMode)\r\n",
                    new UTF8Encoding(true));

                var psi = new ProcessStartInfo
                {
                    FileName = psExe,
                    Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{probe}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                using var process = Process.Start(psi);
                if (process == null)
                    return (false, "не удалось запустить PowerShell");

                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();

                using (var cts = new CancellationTokenSource(PowerShellProbeTimeout))
                {
                    try
                    {
                        await process.WaitForExitAsync(cts.Token).ConfigureAwait(true);
                    }
                    catch (OperationCanceledException)
                    {
                        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                        return (false, $"PowerShell не ответил за {PowerShellProbeTimeout.TotalSeconds:0} с");
                    }
                }

                string output = await stdoutTask.ConfigureAwait(true);
                string error = await stderrTask.ConfigureAwait(true);

                string? line = output.Split('\n').Select(l => l.Trim())
                    .FirstOrDefault(l => l.StartsWith("YFPROBE|", StringComparison.Ordinal));
                if (line == null)
                {
                    string firstError = error.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "нет вывода";
                    return (false, $"PowerShell не выполнил проверочный скрипт (код {process.ExitCode}): {firstError}");
                }

                string[] parts = line.Split('|');
                if (parts.Length < 3 || !int.TryParse(parts[1], out int major))
                    return (false, "не удалось определить версию PowerShell");

                if (major < 5)
                    return (false, $"нужен PowerShell 5.1 или новее, найдена версия {major}");

                if (!parts[2].Equals("FullLanguage", StringComparison.OrdinalIgnoreCase))
                    return (false, $"PowerShell работает в ограниченном режиме ({parts[2]})");

                return (true, string.Empty);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
            finally
            {
                TryDeleteFile(probe);
            }
        }

        // ===================== итог прошлого обновления =====================

        /// <summary>
        /// Если скрипт обновления не смог завершить работу и откатил файлы, он оставляет
        /// причину в update_result.txt. Показываем её один раз при следующем запуске —
        /// иначе пользователь так и не узнал бы, почему версия не поменялась.
        /// </summary>
        public static void ReportPreviousUpdateResult()
        {
            try
            {
                if (!File.Exists(UpdateResultFile)) return;

                string text = File.ReadAllText(UpdateResultFile).Trim();
                File.Delete(UpdateResultFile);
                if (text.Length == 0) return;

                AppLog.Warn("Прошлое автообновление не удалось: " + text);
                ShowError("Прошлая попытка автообновления не удалась. Программа осталась на прежней версии.\n\n" +
                          $"{text}\n\nПодробности: {UpdateLogFile}\nСкачать вручную: {ReleasesPageUrl}");
            }
            catch (Exception ex)
            {
                AppLog.Error("Чтение результата прошлого обновления", ex);
            }
        }

        // ===================== вспомогательное =====================

        private static Version Normalize(Version v) =>
            new Version(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build), Math.Max(0, v.Revision));

        private static bool IsTrustedDownloadUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                return false;

            string host = uri.Host;
            return host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
        }

        // Скрытое главное окно (программа в трее) не может быть владельцем диалога:
        // окно появилось бы за остальными или не появилось вообще.
        private static Window? Owner() =>
            Application.Current?.MainWindow is { IsVisible: true } w ? w : null;

        private static void ShowError(string text) =>
            MessageBox.Show(Owner(), text, "Yaromir Firewall — обновление",
                MessageBoxButton.OK, MessageBoxImage.Error);

        private static void ShowInfo(string text) =>
            MessageBox.Show(Owner(), text, "Yaromir Firewall — обновление",
                MessageBoxButton.OK, MessageBoxImage.Information);

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Yaromir-Firewall-Updater");
            return client;
        }

        private static void TryDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static void TryDeleteDir(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
        }

        private static string Esc(string value) => value.Replace("'", "''");

        // Скрипт для powershell.exe 5.1 (поэтому без ?. , тернарного оператора и &&).
        // Плейсхолдеры @@...@@ подставляются выше; значения экранированы для одинарных кавычек.
        private const string UpdateScriptTemplate = """
$ErrorActionPreference = 'Stop'

$logFile    = '@@LOG@@'
$resultFile = '@@RESULT@@'
$appDir     = '@@APPDIR@@'
$staging    = '@@STAGING@@'
$extractDir = '@@EXTRACT@@'
$backupDir  = '@@BACKUP@@'
$exePath    = '@@EXE@@'
$zipPath    = '@@ZIP@@'
$scriptPath = '@@SCRIPT@@'
$oldPid     = @@PID@@

function Write-Log([string]$text) {
    try {
        Add-Content -LiteralPath $logFile -Value ((Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + '  ' + $text) -Encoding UTF8
    } catch { }
}

$applied  = New-Object System.Collections.ArrayList
$oldAlive = $false
$failure  = $null

try {
    Remove-Item -LiteralPath $resultFile -Force -ErrorAction SilentlyContinue
    Write-Log ('Обновление: ожидаем завершения процесса ' + $oldPid)

    $proc = Get-Process -Id $oldPid -ErrorAction SilentlyContinue
    if ($proc -ne $null) {
        if (-not $proc.WaitForExit(30000)) {
            $oldAlive = $true
            throw 'Старая версия не закрылась за 30 секунд. Файлы не тронуты, обновление отменено.'
        }
    }
    Start-Sleep -Milliseconds 500

    $root  = $staging.TrimEnd('\')
    $files = @(Get-ChildItem -LiteralPath $root -Recurse -File)
    if ($files.Count -eq 0) { throw 'В распакованном обновлении нет файлов.' }

    New-Item -ItemType Directory -Force -Path $backupDir | Out-Null

    foreach ($file in $files) {
        $rel  = $file.FullName.Substring($root.Length).TrimStart('\')
        $dst  = Join-Path $appDir $rel
        $bak  = Join-Path $backupDir $rel
        $item = @{ Rel = $rel; Dst = $dst; Bak = $bak; HadOld = $false }

        if (Test-Path -LiteralPath $dst) {
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $bak) | Out-Null
            Copy-Item -LiteralPath $dst -Destination $bak -Force
            $item.HadOld = $true
        }
        [void]$applied.Add($item)

        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dst) | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $dst -Force
    }

    if (-not (Test-Path -LiteralPath $exePath)) {
        throw 'После копирования не найден исполняемый файл программы.'
    }
    Write-Log ('Обновление: заменено файлов — ' + $applied.Count)
}
catch {
    $failure = $_.Exception.Message
    Write-Log ('ОШИБКА: ' + $failure)

    if (-not $oldAlive) {
        foreach ($entry in $applied) {
            try {
                if ($entry.HadOld) {
                    Copy-Item -LiteralPath $entry.Bak -Destination $entry.Dst -Force
                } else {
                    Remove-Item -LiteralPath $entry.Dst -Force -ErrorAction SilentlyContinue
                }
            }
            catch {
                Write-Log ('Откат не удался для ' + $entry.Rel + ': ' + $_.Exception.Message)
            }
        }
        Write-Log 'Откат выполнен: возвращена прежняя версия.'
    }

    try {
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $resultFile) | Out-Null
        Set-Content -LiteralPath $resultFile -Value $failure -Encoding UTF8
    } catch { }
}

# Программу запускаем в любом случае (новую или откатённую) — но не если старая ещё жива.
if (-not $oldAlive) {
    try {
        Start-Process -FilePath $exePath -WorkingDirectory $appDir
        Write-Log 'Программа запущена.'
    }
    catch {
        Write-Log ('Не удалось запустить программу: ' + $_.Exception.Message)
    }
}

# Бэкап оставляем только при неудаче — для разбора.
if ($failure -eq $null) {
    Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
}
Remove-Item -LiteralPath $extractDir -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $zipPath -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $scriptPath -Force -ErrorAction SilentlyContinue
""";
    }
}
