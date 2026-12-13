using System;
using System.Windows;
using Microsoft.Win32;
using Hardcodet.Wpf.TaskbarNotification;

namespace Yaromir_Firewall_FINAL1
{
    public partial class App : Application
    {
        private TaskbarIcon? _notifyIcon;
        private System.Windows.Controls.MenuItem? _openItem;
        private System.Windows.Controls.MenuItem? _exitItem;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            var sw = System.Diagnostics.Stopwatch.StartNew();

            // БЫЛО: GetProcessesByName("Yaromir_Firewall_FINAL1") — жёстко зашитое имя.
            // Переименуй .exe (или собери под другим именем) — и проверка перестанет
            // работать, разрешая два экземпляра, которые начнут драться за правила firewall.
            using (var self = System.Diagnostics.Process.GetCurrentProcess())
            {
                int selfId = self.Id;
                string selfName = self.ProcessName;

                bool alreadyRunning = false;
                foreach (var other in System.Diagnostics.Process.GetProcessesByName(selfName))
                {
                    using (other)
                    {
                        if (other.Id != selfId) { alreadyRunning = true; break; }
                    }
                }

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

            FirewallService.Instance.Start();
            AppLog.Info($"startup: firewall {sw.ElapsedMilliseconds} ms");
            NetworkMonitor.Instance.Start();
            AppLog.Info($"startup: монитор {sw.ElapsedMilliseconds} ms");

            // Требование 9: наши же запросы к серверу лицензий должны проходить сквозь
            // наши же фильтры. Поэтому сначала ставим служебное правило разрешения для
            // собственного .exe (идемпотентно), и только потом — первую проверку статуса.
            // Всё в фоне: netsh и чтение DPAPI-контейнера не должны тормозить показ окна.
            try
            {
                // Стартовая /status-проверка больше не держит UI: ждём максимум 5 с.
                // Task.Run уводит блокирующее ожидание в фоновый поток (иначе deadlock
                // на UI-контексте). После таймаута проверка НЕ отменяется и продолжает
                // идти в фоне; темы/grace подхватятся по её фактическому завершении.
                var initTask = System.Threading.Tasks.Task.Run(
                    () => LicenseManager.Instance.InitializeAsync().GetAwaiter().GetResult());
                if (!initTask.Wait(TimeSpan.FromSeconds(5)))
                    AppLog.Warn("Лицензии: сервер не ответил за 5 с — окно запускается, проверка продолжится в фоне.");
            }
            catch (Exception ex)
            {
                AppLog.Error("Инициализация лицензий", ex);
            }
            AppLog.Info($"startup: лицензии {sw.ElapsedMilliseconds} ms");

            MainWindow = new MainWindow();
            MainWindow.Show();
            AppLog.Info($"startup: окно {sw.ElapsedMilliseconds} ms");

            // Проверка GitHub-релиза не должна задерживать запуск интерфейса.
            _ = new UpdateManager().CheckAndInstallUpdate();

            AppLog.Ok($"Запуск Yaromir Firewall {SettingsManager.Instance.LastVersion}.");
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
            // Порядок важен: сначала снимаем правила (пока процесс ещё жив и у нас есть
            // права администратора), потом гасим трей. Если исключение в одном шаге
            // прервёт остальные, пользователь останется с заблокированным интернетом.
            // Первым делом гасим лицензии: снимаем таймер периодической проверки,
            // отписываемся от событий питания и освобождаем общий HttpClient.
            // Иначе проверка статуса может стартовать в момент, когда правила firewall
            // уже сняты, а процесс завершается.
            try { LicenseManager.Instance.Shutdown(); }
            catch (Exception ex) { AppLog.Error("Остановка проверки лицензий", ex); }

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
