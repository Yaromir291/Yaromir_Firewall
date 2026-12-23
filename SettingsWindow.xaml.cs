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

            RefreshLocalization();
            Closed += SettingsWindow_Closed;
        }

        private void SettingsWindow_Closed(object? sender, EventArgs e)
        {
            Localization.LanguageChanged -= OnLanguageChanged;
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
        /// Источник правды один — ThemeCatalog: показываем все темы приложения.
        /// </summary>
        private void LoadThemeComboBoxItems()
        {
            ThemeComboBox.Items.Clear();

            foreach (int themeId in ThemeCatalog.GetAvailableThemes())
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
            SaveButton.Content = Localization.T("Save");
            OpenLogButton.Content = Localization.T("OpenLog");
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
