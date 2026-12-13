using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Yaromir_Firewall_FINAL1
{
    public partial class SettingsWindow : Window
    {
        public SettingsWindow()
        {
            InitializeComponent();

            Localization.LanguageChanged += OnLanguageChanged;

            var settings = SettingsManager.Instance;

            // Список тем и выбор текущей теперь делает LoadThemeComboBoxItems —
            // раньше выбор дублировался здесь отдельным циклом.
            LoadThemeComboBoxItems();

            foreach (ComboBoxItem item in LanguageComboBox.Items)
            {
                if (bool.TryParse(item.Tag?.ToString(), out bool tagValue) && tagValue == settings.IsRussian)
                {
                    LanguageComboBox.SelectedItem = item;
                    break;
                }
            }

            // Автозагрузка: показываем фактическое сохранённое значение
            AutoStartCheckBox.IsChecked = settings.AutoStart;

            RefreshProgramsList();
            RefreshLocalization();

            // Пока окно открыто, лицензия может измениться сама: фоновая проверка,
            // выход компьютера из сна, истечение offline-grace. Список тем и строка
            // состояния должны за этим успевать.
            LicenseManager.Instance.Changed += OnLicenseChanged;
            Closed += SettingsWindow_Closed;
        }

        private void SettingsWindow_Closed(object? sender, EventArgs e)
        {
            // Иначе каждое открытое-закрытое окно настроек оставляло бы в LicenseManager
            // ещё один обработчик, который держит ссылку на закрытое окно.
            Localization.LanguageChanged -= OnLanguageChanged;
            LicenseManager.Instance.Changed -= OnLicenseChanged;
        }

        private void OnLanguageChanged()
        {
            Dispatcher.Invoke(() =>
            {
                RefreshComboBoxItems();
                RefreshLocalization();
            });
        }

        /// <summary>
        /// Загружает темы в ComboBox и выбирает сохранённую.
        ///
        /// Источник правды один — ThemeCatalog: базовые темы + разблокированные
        /// достижениями + выданные действующей лицензией. Раньше список хардкодился
        /// здесь отдельно от MainWindow и SettingsManager, и три копии уже начали
        /// расходиться (лицензионные Gold/Silver это окно просто не показывало бы).
        /// </summary>
        private void LoadThemeComboBoxItems()
        {
            ThemeComboBox.Items.Clear();

            foreach (int themeId in ThemeCatalog.GetAvailableThemes(LicenseManager.Instance.GrantedThemeIds))
                ThemeComboBox.Items.Add(new ComboBoxItem { Tag = themeId.ToString() });

            RefreshComboBoxItems();

            int current = SettingsManager.Instance.Theme;
            ThemeComboBox.SelectedItem = null;

            foreach (ComboBoxItem item in ThemeComboBox.Items)
            {
                if (int.TryParse(item.Tag?.ToString(), out int tagValue) && tagValue == current)
                {
                    ThemeComboBox.SelectedItem = item;
                    break;
                }
            }
        }

        private void RefreshComboBoxItems()
        {
            foreach (ComboBoxItem item in ThemeComboBox.Items)
            {
                if (int.TryParse(item.Tag?.ToString(), out int themeId))
                    item.Content = Localization.T(ThemeCatalog.DisplayNameKey(themeId));
                else
                    item.Content = item.Tag?.ToString();
            }

            if (LanguageComboBox.Items.Count >= 2)
            {
                ((ComboBoxItem)LanguageComboBox.Items[0]).Content = Localization.T("LangRussian");
                ((ComboBoxItem)LanguageComboBox.Items[1]).Content = Localization.T("LangEnglish");
            }
        }

        private void RefreshLocalization()
        {
            Title = Localization.T("Settings");
            HeaderText.Text = Localization.T("Settings");
            ThemeLabel.Text = Localization.T("ThemeLabel");
            LanguageLabel.Text = Localization.T("LanguageLabel");
            AutoStartCheckBox.Content = Localization.T("AutoStartLabel");
            AutoStartCheckBox.ToolTip = Localization.T("AutoStartTooltip");
            PortRulesTitle.Text = Localization.T("PortRulesTitle");
            ProgramsLabel.Text = Localization.T("ProgramsLabel");
            AllowedPortsLabel.Text = Localization.T("AllowedPortsLabel");
            BlockedPortsLabel.Text = Localization.T("BlockedPortsLabel");
            PortInputLabel.Text = Localization.T("PortInputLabel");
            AddProgramButton.Content = Localization.T("Add");
            RemoveProgramButton.Content = Localization.T("Remove");
            AllowPortButton.Content = Localization.T("Allow");
            BlockPortButton.Content = Localization.T("Block");
            RemovePortButton.Content = Localization.T("Remove");
            SaveButton.Content = Localization.T("Save");
            OpenLogButton.Content = Localization.T("OpenLog");
            NewProgramTextBox.ToolTip = Localization.T("NewProgramTooltip");
            PortTextBox.ToolTip = Localization.T("PortTooltip");

            PromoTitle.Text = Localization.T("PromoSectionTitle");
            PromoCodeLabel.Text = Localization.T("PromoCodeLabel");
            PromoCodeTextBox.ToolTip = Localization.T("PromoCodeTooltip");
            PromoActivateButton.Content = Localization.T("PromoActivate");
            CheckLicensesButton.Content = Localization.T("PromoCheckNow");
            PromoDeviceIdLabel.Text = Localization.T("PromoDeviceIdLabel");
            DeviceIdTextBox.ToolTip = Localization.T("PromoDeviceIdTooltip");
            CopyDeviceIdButton.Content = Localization.T("Copy");
            TransferCodeButton.Content = Localization.T("PromoTransfer");

            // Состояние лицензии и последний ответ — тоже строки из таблицы,
            // поэтому при смене языка их надо перерисовать.
            RefreshPromoSection();
        }

        // ===== Промокоды и лицензия на темы =====

        /// <summary>Запрос на активацию уже выполняется — не даём нажать кнопку второй раз.</summary>
        private bool _promoBusy;

        /// <summary>
        /// Ключ последней показанной строки результата. Храним ключ, а не текст,
        /// чтобы при смене языка сообщение перевелось, а не осталось старым.
        /// </summary>
        private string? _lastPromoMessageKey;
        private string? _lastPromoWarningKey;
        private double _lastRetryAfterSeconds;

        private void OnLicenseChanged()
        {
            // Событие приходит из фонового таймера/потока проверки — в UI только через Dispatcher.
            Dispatcher.Invoke(() =>
            {
                LoadThemeComboBoxItems();
                RefreshPromoSection();
            });
        }

        /// <summary>
        /// Перерисовывает блок промокодов по текущему снимку лицензии.
        /// Все строки берутся из таблицы локализации по ключу: ни сырой error-строки
        /// сервера, ни HTTP-кода на экране не появляется (требования 3 и 10).
        /// </summary>
        private void RefreshPromoSection()
        {
            var snapshot = LicenseManager.Instance.Snapshot;

            string state = Localization.T(snapshot.StatusLineKey);

            if (snapshot.LastVerifiedUtc.HasValue)
                state += " " + Localization.T("PromoLastVerified", LicenseStore.FormatUtc(snapshot.LastVerifiedUtc.Value));

            if (snapshot.ExpiresAt.HasValue)
                state += " " + Localization.T("PromoExpiresAt", LicenseStore.FormatUtc(snapshot.ExpiresAt.Value));

            if (snapshot.Status == LicenseStatus.ActiveWithinGrace && snapshot.GraceHoursLeft.HasValue)
                state += " " + Localization.T("PromoGraceLeft", (int)Math.Round(snapshot.GraceHoursLeft.Value));

            PromoStateText.Text = state;

            PromoLicensesList.Items.Clear();
            foreach (var row in snapshot.Rows)
            {
                string rowState = Localization.T(row.StateKey);
                PromoLicensesList.Items.Add($"…{row.CodeSuffix} — {rowState} — {row.Themes} — {Localization.T("PromoLastVerified", row.LastVerified)}");
            }
            if (snapshot.Rows.Count == 0)
                PromoLicensesList.Items.Add(Localization.T("PromoNoLicenses"));

            // Код устройства показываем всегда: он нужен и для активации, и для переноса.
            try
            {
                DeviceIdTextBox.Text = LicenseManager.Instance.DeviceId;
            }
            catch (Exception ex)
            {
                AppLog.Error("Не удалось показать код устройства в настройках", ex);
                DeviceIdTextBox.Text = string.Empty;
            }

            // Модель сервера допускает повторную активацию и несколько разных кодов.
            PromoCodeTextBox.IsEnabled = !_promoBusy;
            PromoActivateButton.IsEnabled = !_promoBusy;

            string resultText = _lastPromoMessageKey == null ? string.Empty
                : (_lastRetryAfterSeconds > 0
                    ? Localization.T(_lastPromoMessageKey, Math.Ceiling(_lastRetryAfterSeconds))
                    : Localization.T(_lastPromoMessageKey));
            if (_lastPromoWarningKey != null)
                resultText = Localization.T(_lastPromoWarningKey) + "\n" + resultText;
            PromoResultText.Text = resultText;
        }

        private async void PromoActivate_Click(object sender, RoutedEventArgs e)
        {
            if (_promoBusy) return;

            var manager = LicenseManager.Instance;

            _promoBusy = true;
            _lastPromoMessageKey = "PromoBusy";
            RefreshPromoSection();

            ActivationResult result;
            try
            {
                // Внутри: маска кода в лог (только последние 4 символа), ретраи,
                // сохранение лицензии в DPAPI-контейнер. Промокод не сохраняется.
                result = await manager.ActivateAsync(PromoCodeTextBox.Text);
            }
            catch (Exception ex)
            {
                // ActivateAsync сам перехватывает сетевые сбои; сюда долетает только
                // нечто совсем неожиданное. Показываем нейтральный текст, детали — в лог.
                AppLog.Error("Сбой при активации промокода", ex);
                result = ActivationResult.Of(ActivationResultKind.ClientError, "PromoErrGeneric");
            }
            finally
            {
                _promoBusy = false;
            }

            _lastPromoMessageKey = result.MessageKey;
            _lastPromoWarningKey = result.WarningKey;
            _lastRetryAfterSeconds = result.RetryAfterSeconds;

            if (result.Kind == ActivationResultKind.Success ||
                result.Kind == ActivationResultKind.AlreadyActivated)
            {
                // Промокод после успешной активации не нужен и не хранится (требование 2):
                // стираем его и из поля ввода, чтобы не остался в памяти окна и в скриншотах.
                PromoCodeTextBox.Clear();
                LoadThemeComboBoxItems();
            }

            RefreshPromoSection();
        }

        private async void CheckLicenses_Click(object sender, RoutedEventArgs e)
        {
            if (_promoBusy) return;
            _promoBusy = true;
            RefreshPromoSection();
            try
            {
                await LicenseManager.Instance.RevalidateAsync("manual");
                _lastPromoMessageKey = "PromoCheckCompleted";
            }
            catch (Exception ex)
            {
                AppLog.Error("Ручная проверка лицензий", ex);
                _lastPromoMessageKey = "PromoErrServerUnreachable";
            }
            finally
            {
                _promoBusy = false;
                RefreshPromoSection();
            }
        }

        private void CopyDeviceId_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(DeviceIdTextBox.Text))
                    Clipboard.SetText(DeviceIdTextBox.Text);

                _lastPromoMessageKey = "PromoDeviceIdCopied";
            }
            catch (Exception ex)
            {
                // Буфер обмена бывает занят другим процессом — ронять окно из-за этого не стоит.
                AppLog.Error("Не удалось скопировать код устройства в буфер обмена", ex);
                _lastPromoMessageKey = "PromoErrGeneric";
            }

            RefreshPromoSection();
        }

        private void TransferCode_Click(object sender, RoutedEventArgs e)
        {
            // Требование 11: перенос лицензии на новое устройство НЕ реализуем.
            // Заглушка честно говорит, что функции пока нет, и подсказывает сохранить
            // код устройства — он и есть основа будущего переноса.
            AppLog.Info("Пользователь нажал «Ввести код переноса» — функция ещё не реализована.");

            MessageBox.Show(
                Localization.T("PromoTransferNotImplemented"),
                Localization.T("Information"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        private void RefreshProgramsList()
        {
            var settings = SettingsManager.Instance;
            ProgramsListBox.Items.Clear();
            foreach (var rule in settings.ProgramPortRules)
                ProgramsListBox.Items.Add(rule.ProgramName);
        }

        private void ProgramsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            RefreshPortsLists();
        }

        private void RefreshPortsLists()
        {
            AllowedPortsListBox.Items.Clear();
            BlockedPortsListBox.Items.Clear();

            if (ProgramsListBox.SelectedItem == null) return;

            string programName = ProgramsListBox.SelectedItem.ToString() ?? "";
            var settings = SettingsManager.Instance;
            var rule = settings.ProgramPortRules.FirstOrDefault(r => r.ProgramName == programName);
            if (rule == null) return;

            foreach (int port in rule.AllowedPorts.OrderBy(p => p))
                AllowedPortsListBox.Items.Add(port);
            foreach (int port in rule.BlockedPorts.OrderBy(p => p))
                BlockedPortsListBox.Items.Add(port);
        }

        private void AddProgram_Click(object sender, RoutedEventArgs e)
        {
            string name = NewProgramTextBox.Text.Trim();
            if (string.IsNullOrEmpty(name))
            {
                MessageBox.Show(Localization.T("ErrEnterProgram"), Localization.T("Error"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var settings = SettingsManager.Instance;
            if (settings.ProgramPortRules.Any(r => r.ProgramName.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(Localization.T("ErrProgramExists"), Localization.T("Error"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            settings.ProgramPortRules.Add(new ProgramPortRule { ProgramName = name });
            NewProgramTextBox.Clear();
            RefreshProgramsList();
        }

        private void RemoveProgram_Click(object sender, RoutedEventArgs e)
        {
            if (ProgramsListBox.SelectedItem == null)
            {
                MessageBox.Show(Localization.T("ErrSelectProgramRemove"), Localization.T("Error"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string programName = ProgramsListBox.SelectedItem.ToString() ?? "";
            var settings = SettingsManager.Instance;
            var rule = settings.ProgramPortRules.FirstOrDefault(r => r.ProgramName == programName);

            if (rule != null)
            {
                var result = MessageBox.Show(
                    Localization.T("ConfirmRemoveProgram", programName),
                    Localization.T("Confirmation"),
                    MessageBoxButton.YesNo, MessageBoxImage.Question);

                if (result == MessageBoxResult.Yes)
                {
                    settings.ProgramPortRules.Remove(rule);
                    RefreshProgramsList();
                    AllowedPortsListBox.Items.Clear();
                    BlockedPortsListBox.Items.Clear();
                }
            }
        }

        private void AllowPort_Click(object sender, RoutedEventArgs e)
        {
            AddPortToRule(true);
        }

        private void BlockPort_Click(object sender, RoutedEventArgs e)
        {
            AddPortToRule(false);
        }

        private void AddPortToRule(bool allow)
        {
            if (ProgramsListBox.SelectedItem == null)
            {
                MessageBox.Show(Localization.T("ErrSelectProgramFirst"), Localization.T("Error"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!int.TryParse(PortTextBox.Text.Trim(), out int port) || port < 1 || port > 65535)
            {
                MessageBox.Show(Localization.T("ErrInvalidPort"), Localization.T("Error"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string programName = ProgramsListBox.SelectedItem.ToString() ?? "";
            var settings = SettingsManager.Instance;
            var rule = settings.ProgramPortRules.FirstOrDefault(r => r.ProgramName == programName);
            if (rule == null) return;

            if (allow)
            {
                if (rule.BlockedPorts.Contains(port)) rule.BlockedPorts.Remove(port);
                if (!rule.AllowedPorts.Contains(port)) rule.AllowedPorts.Add(port);
            }
            else
            {
                if (rule.AllowedPorts.Contains(port)) rule.AllowedPorts.Remove(port);
                if (!rule.BlockedPorts.Contains(port)) rule.BlockedPorts.Add(port);
            }

            PortTextBox.Clear();
            RefreshPortsLists();
        }

        private void RemovePort_Click(object sender, RoutedEventArgs e)
        {
            if (ProgramsListBox.SelectedItem == null)
            {
                MessageBox.Show(Localization.T("ErrSelectProgramFirst"), Localization.T("Error"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!int.TryParse(PortTextBox.Text.Trim(), out int port) || port < 1 || port > 65535)
            {
                MessageBox.Show(Localization.T("ErrInvalidPort"), Localization.T("Error"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string programName = ProgramsListBox.SelectedItem.ToString() ?? "";
            var settings = SettingsManager.Instance;
            var rule = settings.ProgramPortRules.FirstOrDefault(r => r.ProgramName == programName);
            if (rule == null) return;

            bool removed = false;
            if (rule.AllowedPorts.Contains(port)) { rule.AllowedPorts.Remove(port); removed = true; }
            if (rule.BlockedPorts.Contains(port)) { rule.BlockedPorts.Remove(port); removed = true; }

            if (removed)
            {
                PortTextBox.Clear();
                RefreshPortsLists();
            }
            else
            {
                MessageBox.Show(Localization.T("PortNotFound"), Localization.T("Information"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void PortTextBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            e.Handled = !e.Text.All(char.IsDigit);
        }

        // ===== Открыть лог =====
        private void OpenLog_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string logPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "Yaromir_Firewall",
                    "firewall_log.txt");

                if (!File.Exists(logPath))
                {
                    MessageBox.Show(Localization.T("LogNotFound"), Localization.T("Information"), MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = logPath,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, Localization.T("Error"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            var settings = SettingsManager.Instance;

            if (ThemeComboBox.SelectedItem is ComboBoxItem themeItem)
                if (int.TryParse(themeItem.Tag?.ToString(), out int themeValue))
                    settings.Theme = themeValue;

            if (LanguageComboBox.SelectedItem is ComboBoxItem langItem)
                if (bool.TryParse(langItem.Tag?.ToString(), out bool langValue))
                    settings.IsRussian = langValue;

            // Автозагрузку меняем в системе только если пользователь реально переключил чекбокс
            bool wantAutoStart = AutoStartCheckBox.IsChecked == true;
            bool autoStartChanged = wantAutoStart != settings.AutoStart;
            settings.AutoStart = wantAutoStart;

            settings.Save();

            // schtasks — отдельный процесс, на UI-потоке его ждать незачем.
            // Если операция не успеет завершиться, Apply() отработает при следующем
            // старте (App.OnStartup зовёт его каждый раз) — состояние само выровняется.
            if (autoStartChanged)
                System.Threading.Tasks.Task.Run(() => AutostartManager.Apply(settings.AutoStart));

            Localization.SetLanguage(settings.IsRussian);

            if (Application.Current.MainWindow is MainWindow mw)
                mw.ApplyTheme(settings.Theme);

            MessageBox.Show(Localization.T("SettingsSaved"), "Yaromir Firewall", MessageBoxButton.OK, MessageBoxImage.Information);
            Close();
        }

        private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as System.Windows.Controls.Button;
            if (button != null) button.IsEnabled = false;
            try
            {
                await new UpdateManager().CheckAndInstallUpdate(manual: true);
            }
            finally
            {
                if (button != null) button.IsEnabled = true;
            }
        }
    }
}
