using System;
using System.Windows;
using Microsoft.Win32;
using Hardcodet.Wpf.TaskbarNotification;
using System.ComponentModel;
using System.Linq;
using System.Security.Principal;

namespace Yaromir_Firewall_FINAL1
{
    public partial class App : Application
    {
        private TaskbarIcon? _notifyIcon;
        private System.Windows.Controls.MenuItem? _openItem;
        private System.Windows.Controls.MenuItem? _exitItem;

        // Маркер аргумента: «меня уже перезапустили с повышением». Защита от бесконечного цикла
        // перезапусков, если UAC отработал, но права по какой-то причине всё равно не получены.
        private const string ElevatedMarker = "--yf-elevated";

        // Ранний выход (перезапуск с повышением / отказ UAC): сервисы не запускались,
        // поэтому OnExit не должен их «останавливать» и снимать чужие правила firewall.
        private bool _skipCleanup;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            var sw = System.Diagnostics.Stopwatch.StartNew();

            // netsh advfirewall без повышения отвечает «requires elevation» на каждую команду.
            // Манифест requireAdministrator в exe может потеряться (сборка не на Windows,
            // другая упаковка релиза), поэтому права проверяем по факту, а не доверяем манифесту.
            // Это делаем ДО чтения настроек: Load() перезаписывает settings.json, а повышенной
            // копии нужно увидеть прежнюю версию, чтобы понять, обновились ли мы.
            bool relaunched = Array.IndexOf(e.Args, ElevatedMarker) >= 0;
            if (!IsElevated())
            {
                AppLog.Warn("startup: нет прав администратора" + (relaunched ? " (после перезапуска)" : ""));
                _skipCleanup = true;

                if (relaunched || !TryRelaunchElevated(e.Args))
                {
                    Localization.SetLanguage(SettingsManager.PeekIsRussian());
                    MessageBox.Show(Localization.T("NeedAdmin"), Localization.T("NeedAdminTitle"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }

                Shutdown();
                return;
            }
            AppLog.Info("startup: права администратора подтверждены");

            // БЫЛО: GetProcessesByName("Yaromir_Firewall_FINAL1") — жёстко зашитое имя.
            // Переименуй .exe (или собери под другим именем) — и проверка перестанет
            // работать, разрешая два экземпляра, которые начнут драться за правила firewall.
            using (var self = System.Diagnostics.Process.GetCurrentProcess())
            {
                int selfId = self.Id;
                string selfName = self.ProcessName;

                // Перезапущенная копия до 3 с ждёт выхода родителя (он закрывается сразу после
                // запуска), иначе поймаем ложное «Программа уже запущена».
                bool alreadyRunning = IsAnotherInstanceRunning(selfName, selfId, waitForParent: relaunched);

                if (alreadyRunning)
                {
                    MessageBox.Show(Localization.T("AlreadyRunning"), "Yaromir Firewall", MessageBoxButton.OK, MessageBoxImage.Information);
                    Shutdown();
                    return;
                }
            }

            SettingsManager.Instance.Load();
            AppLog.Info($"startup: настройки {sw.ElapsedMilliseconds} ms");
            Localization.SetLanguage(SettingsManager.Instance.IsRussian);

            // Сверка версий — ЛОКАЛЬНАЯ и мгновенная, до загрузки правил: от неё зависит, нужна ли
            // миграция (чистка правил старых версий). Проверка новой версии на GitHub — сетевая
            // и может длиться десятки секунд, поэтому защита НЕ ждёт её (см. ниже).
            if (SettingsManager.Instance.VersionChanged)
                AppLog.Info($"startup: версия {(string.IsNullOrEmpty(SettingsManager.Instance.PreviousVersion) ? "—" : SettingsManager.Instance.PreviousVersion)} → {SettingsManager.CurrentVersion}: первый запуск или обновление, выполняем миграцию правил.");
            else
                AppLog.Info($"startup: версия {SettingsManager.CurrentVersion} без изменений, миграция правил не нужна.");

            // Путь к иконке в папке с .exe
            string iconPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icon.ico");

            _notifyIcon = new TaskbarIcon();

            try
            {
                if (System.IO.File.Exists(iconPath))
                {
                    _notifyIcon.Icon = new System.Drawing.Icon(iconPath);
                }
                else
                {
                    string exePath;
                    using (var self = System.Diagnostics.Process.GetCurrentProcess())
                        exePath = self.MainModule?.FileName ?? "shell32.dll";

                    _notifyIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("Иконка в трее", ex);
            }

            _notifyIcon.ContextMenu = new System.Windows.Controls.ContextMenu();

            _openItem = new System.Windows.Controls.MenuItem();
            _openItem.Click += (s, ev) => { MainWindow?.Show(); MainWindow?.Activate(); };
            _notifyIcon.ContextMenu.Items.Add(_openItem);

            _exitItem = new System.Windows.Controls.MenuItem();
            _exitItem.Click += (s, ev) =>
            {
                if (MainWindow is MainWindow mw)
                    mw.AllowExit = true;
                Shutdown();
            };
            _notifyIcon.ContextMenu.Items.Add(_exitItem);

            _notifyIcon.Visibility = Visibility.Visible;

            // Локализация трея
            Localization.LanguageChanged += RefreshTrayLocalization;
            RefreshTrayLocalization();

            // БЫЛО: значение в HKCU\...\Run записывалось безусловно при каждом старте,
            // а DeleteValue не встречался во всём проекте — отключить автозагрузку было
            // невозможно даже через удаление программы. Плюс ключ Run запускает процесс
            // БЕЗ повышения, а у нас requireAdministrator → UAC при каждом входе.
            //
            // СТАЛО: AutostartManager ставит задачу Планировщика с /RL HIGHEST
            // (стартует без запроса UAC) и умеет всё это снимать. Уважает настройку пользователя.
            // В фоне: schtasks.exe — отдельный процесс, незачем тормозить им запуск окна.
            System.Threading.Tasks.Task.Run(() => AutostartManager.Apply(SettingsManager.Instance.AutoStart));

            // Правила базовой защиты загружаем сразу и без ожидания сети: защита не должна
            // зависеть от доступности GitHub (оффлайн или при зависшем соединении машина иначе
            // осталась бы открытой на время таймаута). Новая версия, если найдётся, подменит
            // exe позже, а новая копия заново применит свои правила.
            FirewallService.Instance.Start(runMigration: SettingsManager.Instance.VersionChanged);
            AppLog.Info($"startup: firewall {sw.ElapsedMilliseconds} ms");
            NetworkMonitor.Instance.Start();
            AppLog.Info($"startup: монитор {sw.ElapsedMilliseconds} ms");

            MainWindow = new MainWindow();
            MainWindow.Show();
            AppLog.Info($"startup: окно {sw.ElapsedMilliseconds} ms");

            // Если прошлое автообновление откатилось из-за ошибки — сообщаем об этом один раз.
            UpdateManager.ReportPreviousUpdateResult();

            // Проверка GitHub-релиза не должна задерживать запуск интерфейса.
            _ = new UpdateManager().CheckAndInstallUpdate();

            AppLog.Ok($"Запуск Yaromir Firewall {SettingsManager.Instance.LastVersion}.");
        }

        private static bool IsElevated()
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch (Exception ex)
            {
                AppLog.Error("Проверка прав администратора", ex);
                return false;
            }
        }

        /// <summary>
        /// Перезапускает себя с запросом UAC. Verb="runas" работает и у exe без манифеста.
        /// false — UAC отклонён или запуск не удался (причина в логе).
        /// </summary>
        private static bool TryRelaunchElevated(string[] args)
        {
            try
            {
                string? exePath;
                using (var self = System.Diagnostics.Process.GetCurrentProcess())
                    exePath = self.MainModule?.FileName;
                if (string.IsNullOrEmpty(exePath)) return false;

                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = string.Join(" ", new[] { ElevatedMarker }.Concat(args.Select(QuoteArg))),
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
                };

                using var started = System.Diagnostics.Process.Start(psi);
                return started != null;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                AppLog.Warn("Запрос UAC отклонён пользователем.");
                return false;
            }
            catch (Exception ex)
            {
                AppLog.Error("Перезапуск с повышением прав", ex);
                return false;
            }
        }

        private static string QuoteArg(string a) =>
            a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0
                ? a
                : "\"" + a.Replace("\"", "\\\"") + "\"";

        private static bool IsAnotherInstanceRunning(string selfName, int selfId, bool waitForParent)
        {
            var deadline = DateTime.UtcNow + (waitForParent ? TimeSpan.FromSeconds(3) : TimeSpan.Zero);
            while (true)
            {
                bool other = false;
                foreach (var p in System.Diagnostics.Process.GetProcessesByName(selfName))
                {
                    using (p)
                    {
                        if (p.Id != selfId) other = true;
                    }
                }

                if (!other) return false;
                if (DateTime.UtcNow >= deadline) return true;
                System.Threading.Thread.Sleep(100);
            }
        }

        private void RefreshTrayLocalization()
        {
            if (_notifyIcon == null) return;
            _notifyIcon.ToolTipText = Localization.T("TrayTooltip");
            if (_openItem != null) _openItem.Header = Localization.T("TrayOpen");
            if (_exitItem != null) _exitItem.Header = Localization.T("TrayExit");
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (_skipCleanup)
            {
                base.OnExit(e);
                return;
            }

            // Порядок важен: сначала снимаем правила (пока процесс ещё жив и у нас есть
            // права администратора), потом гасим трей. Если исключение в одном шаге
            // прервёт остальные, пользователь останется с заблокированным интернетом.
            try { NetworkMonitor.Instance.Stop(); }
            catch (Exception ex) { AppLog.Error("Остановка мониторинга", ex); }

            try { FirewallService.Instance.Stop(); }
            catch (Exception ex) { AppLog.Error("Снятие правил firewall", ex); }

            try
            {
                Localization.LanguageChanged -= RefreshTrayLocalization;
                _notifyIcon?.Dispose();
            }
            catch (Exception ex) { AppLog.Error("Закрытие трея", ex); }

            AppLog.Ok("Приложение завершено.");
            base.OnExit(e);
        }
    }
}
