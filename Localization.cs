using System;
using System.Collections.Generic;

namespace Yaromir_Firewall_FINAL1
{
    public static class Localization
    {
        public static event Action? LanguageChanged;

        public static bool IsRussian { get; private set; } = true;

        public static void SetLanguage(bool isRussian)
        {
            if (IsRussian == isRussian) return;
            IsRussian = isRussian;
            LanguageChanged?.Invoke();
        }

        public static string T(string key)
        {
            var dict = IsRussian ? Ru : En;
            return dict.TryGetValue(key, out var s) ? s : key;
        }

        public static string T(string key, params object[] args)
        {
            return string.Format(T(key), args);
        }

        private static readonly Dictionary<string, string> Ru = new Dictionary<string, string>
        {
            // ===== MainWindow =====
            ["TooltipTheme"] = "Сменить тему",
            ["TooltipLang"] = "Сменить язык",
            ["TooltipAbout"] = "О программе",
            ["TooltipSettings"] = "Настройки",
            ["TooltipAchievements"] = "Достижения",
            ["OpenMonitor"] = "Открыть мониторинг",
            ["WhiteList"] = "Белый список",
            ["BlackList"] = "Чёрный список",
            ["StatusRules"] = "Активно правил: {0}",
            ["LicenseLine"] = "© 2026 Яромир. Лицензия Apache 2.0.",

            // ===== Достижения =====
            ["Achievements"] = "Достижения",
            ["InDevelopment"] = "В разработке!",
            ["Veteran_Title"] = "Ветеран",
            ["Veteran_Description"] = "Вы скачали самую первую версию нашего проекта! Спасибо!",
            ["Veteran_Unlocked"] = "Разблокировано: Золотая тема",
            ["Warrior_Title"] = "Опытный воин",
            ["Warrior_Description"] = "Вы скачали версию 2.0 нашего проекта! Спасибо!",
            ["Warrior_Unlocked"] = "Разблокировано: Серебряная тема",
            ["Close"] = "Закрыть",

            // ===== Трей =====
            ["TrayTooltip"] = "Yaromir Firewall — защита подключений",
            ["TrayOpen"] = "Открыть",
            ["TrayExit"] = "Выход",
            ["AlreadyRunning"] = "Программа уже запущена!",

            // ===== MonitorWindow =====
            ["Monitoring"] = "Мониторинг",
            ["Back"] = "Назад",
            ["ColProcess"] = "Имя",
            ["ColPid"] = "PID",
            ["ColLocalPort"] = "Локальный порт",
            ["ColRemote"] = "Удалённый IP:порт",
            ["ColProtocol"] = "Протокол",
            ["ColStatus"] = "Статус",
            ["RefreshRateLabel"] = "Частота обновления:",
            ["RefreshFast"] = "Быстро (1 сек)",
            ["RefreshModerate"] = "Умеренно (5 сек)",
            ["RefreshSlow"] = "Медленно (10 сек)",

            // ===== White/Black List =====
            ["Add"] = "Добавить",
            ["Remove"] = "Удалить",
            ["ClearAll"] = "Очистить всё",
            ["Confirmation"] = "Подтверждение",
            ["ConfirmClearWhite"] = "Очистить весь белый список?",
            ["ConfirmClearBlack"] = "Очистить весь чёрный список?",
            ["DialogExeFilter"] = "Исполняемые файлы (*.exe)|*.exe|Все файлы (*.*)|*.*",
            ["DialogTitleWhite"] = "Выберите программу для добавления в белый список",
            ["DialogTitleBlack"] = "Выберите программу для блокировки",

            // ===== SettingsWindow =====
            ["Settings"] = "Настройки",
            ["ThemeLabel"] = "Тема:",
            ["ThemeLight"] = "Светлая",
            ["ThemeDark"] = "Тёмная",
            ["ThemeSystem"] = "Системная",
            ["ThemeNeon"] = "Неон",
            ["ThemeGold"] = "Золотая",
            ["ThemeSilver"] = "Серебряная",
            ["ThemeNewYear"] = "Новый год",
            ["LanguageLabel"] = "Язык:",
            ["AutoStartLabel"] = "Запускать вместе с Windows",
            ["AutoStartTooltip"] = "Программа будет запускаться при входе в систему без окна UAC.\nОтключи, если хочешь запускать её вручную.",
            ["RuleApplyFailed"] = "Не удалось применить правило файрвола для \"{0}\".\n\nПричина: {1}\n\nПодробности — в логе (кнопка «Открыть лог» в настройках).",
            ["PartialFailure"] = "Готово, но для {0} элемент(ов) правила снять не удалось. Подробности — в логе.",
            ["LangRussian"] = "Русский",
            ["LangEnglish"] = "Английский",
            ["PortRulesTitle"] = "Правила портов для программ",
            ["ProgramsLabel"] = "Программы:",
            ["NewProgramTooltip"] = "Введите имя программы (например, chrome.exe)",
            ["AllowedPortsLabel"] = "Разрешённые порты:",
            ["BlockedPortsLabel"] = "Запрещённые порты:",
            ["PortInputLabel"] = "Добавить / удалить порт:",
            ["PortTooltip"] = "Введите номер порта (1-65535)",
            ["Allow"] = "Разрешить",
            ["Block"] = "Запретить",
            ["Save"] = "Сохранить",
            ["OpenLog"] = "Открыть лог",
            ["LogNotFound"] = "Файл лога ещё не создан.",
            ["ErrEnterProgram"] = "Введите имя программы!",
            ["ErrProgramExists"] = "Такая программа уже есть в списке!",
            ["ErrSelectProgramRemove"] = "Выберите программу для удаления!",
            ["ErrSelectProgramFirst"] = "Сначала выберите программу!",
            ["ConfirmRemoveProgram"] = "Удалить программу \"{0}\" и все её правила?",
            ["ErrInvalidPort"] = "Введите корректный номер порта (1-65535)!",
            ["PortNotFound"] = "Такой порт не найден в правилах выбранной программы!",
            ["SettingsSaved"] = "Настройки сохранены!",
            ["Error"] = "Ошибка",
            ["Information"] = "Информация",

            // ===== AboutWindow =====
            ["About"] = "О программе",
            ["Version"] = "Версия {0}",
            ["Copyright"] = "© 2026 Яромир. Все права защищены.",
            ["LicenseAbout"] = "Исходный код доступен под лицензией Apache 2.0.",
            ["Trademark"] = "Логотип и название являются товарными знаками автора.",

            // ===== PromptWindow =====
            ["NewConnection"] = "Новое подключение",
            ["BlockAndKill"] = "Запретить и завершить",
            ["OnlyOnce"] = "Только в этот раз",
            // ===== Промокоды и лицензия на темы =====
            // Сырые строки ошибок сервера (error=...) пользователю не показываются:
            // здесь только нейтральные тексты, одинаковые для всех причин отказа.
            ["PromoSectionTitle"] = "Промокоды",
            ["PromoCodeLabel"] = "Промокод:",
            ["PromoCodeTooltip"] = "Введите промокод, полученный от разработчика, и нажмите «Активировать».",
            ["PromoActivate"] = "Активировать",
            ["PromoCheckNow"] = "Проверить сейчас",
            ["PromoCheckCompleted"] = "Проверка лицензий завершена.",
            ["PromoNoLicenses"] = "Сохранённых активаций нет.",
            ["PromoBusy"] = "Проверяем промокод…",
            ["PromoDeviceIdLabel"] = "Код устройства:",
            ["PromoDeviceIdTooltip"] = "Этот код привязывает лицензию к компьютеру. Он не секретный — его можно показывать разработчику при обращении в поддержку.",
            ["Copy"] = "Копировать",
            ["PromoDeviceIdCopied"] = "Код устройства скопирован.",
            ["PromoTransfer"] = "Ввести код переноса",
            ["PromoTransferNotImplemented"] = "Перенос лицензии на другое устройство пока не реализован. Сохраните код устройства — он понадобится, когда функция появится.",
            ["PromoLastVerified"] = "Последняя проверка: {0}.",
            ["PromoExpiresAt"] = "Действует до: {0}.",
            ["PromoGraceLeft"] = "Без связи с сервером темы работают ещё {0} ч.",
            // Состояния лицензии (одна строка, без технических подробностей)
            ["PromoStateNotActivated"] = "Лицензия не активирована: доступны базовые темы.",
            ["PromoStateActive"] = "Лицензия активна, дополнительные темы разблокированы.",
            ["PromoStateActiveWithinGrace"] = "Лицензия активна по кэшу: связаться с сервером не удалось.",
            ["PromoStateGraceExhausted"] = "Дополнительные темы отключены: лицензию давно не удавалось проверить. Подключитесь к интернету.",
            ["PromoStateExpired"] = "Срок действия лицензии истёк, дополнительные темы отключены.",
            ["PromoStateRevoked"] = "Лицензия отозвана, дополнительные темы отключены.",
            ["PromoStateNotFound"] = "Сервер не подтвердил эту активацию, дополнительные темы отключены.",
            ["PromoStateClientError"] = "Не удалось проверить лицензию из-за ошибки приложения.",
            ["PromoStateConfigError"] = "Проверка лицензий недоступна: неверно настроено подключение к серверу.",
            ["PromoStateRateLimited"] = "Сервер попросил повременить с проверками, повторим позже.",
            ["PromoStateUnreachable"] = "Нет связи с сервером лицензий.",
            ["PromoStateCheckFailed"] = "Последняя проверка лицензии не удалась.",
            // Ответы на активацию
            ["PromoOkActivated"] = "Промокод активирован! Дополнительные темы разблокированы.",
            ["PromoOkAlreadyActivated"] = "Этот промокод уже активирован на данном устройстве — темы доступны.",
            ["PromoErrEmptyCode"] = "Введите промокод.",
            ["PromoErrInvalidCharacters"] = "Код содержит посторонние символы (например, русские буквы вместо латинских). Введите код латиницей.",
            ["PromoErrInvalidLength"] = "Код неполный или слишком длинный.",
            ["PromoCodeAmbiguousCharacters"] = "Проверьте символы: в кодах не бывает I, O, 0 и 1.",
            ["PromoErrInvalidCode"] = "Промокод не найден, уже использован или отозван.",
            ["PromoErrRateLimited"] = "Слишком много попыток, подождите {0} секунд.",
            ["PromoErrRejected"] = "Сервер отклонил активацию. Попробуйте позже.",
            ["PromoErrServerUnreachable"] = "Не удалось связаться с сервером активации. Проверьте интернет и попробуйте позже.",
            ["PromoErrSaveFailed"] = "Сервер принял промокод, но сохранить лицензию на этом компьютере не удалось. Попробуйте ещё раз.",
            ["PromoErrConfig"] = "Активация сейчас недоступна из-за ошибки настроек приложения. Напишите разработчику.",
            ["PromoErrGeneric"] = "Не удалось активировать промокод. Попробуйте позже.",
        };

        private static readonly Dictionary<string, string> En = new Dictionary<string, string>
        {
            // ===== MainWindow =====
            ["TooltipTheme"] = "Switch theme",
            ["TooltipLang"] = "Switch language",
            ["TooltipAbout"] = "About",
            ["TooltipSettings"] = "Settings",
            ["TooltipAchievements"] = "Achievements",
            ["OpenMonitor"] = "Open Monitor",
            ["WhiteList"] = "Whitelist",
            ["BlackList"] = "Blacklist",
            ["StatusRules"] = "Active rules: {0}",
            ["LicenseLine"] = "© 2026 Yaromir. Apache 2.0 License.",

            // ===== Достижения =====
            ["Achievements"] = "Achievements",
            ["InDevelopment"] = "In development!",
            ["Veteran_Title"] = "Veteran",
            ["Veteran_Description"] = "You downloaded the very first version of our project! Thank you!",
            ["Veteran_Unlocked"] = "Unlocked: Gold theme",
            ["Warrior_Title"] = "Experienced Warrior",
            ["Warrior_Description"] = "You downloaded version 2.0 of our project! Thank you!",
            ["Warrior_Unlocked"] = "Unlocked: Silver theme",
            ["Close"] = "Close",

            // ===== Трей =====
            ["TrayTooltip"] = "Yaromir Firewall — connection protection",
            ["TrayOpen"] = "Open",
            ["TrayExit"] = "Exit",
            ["AlreadyRunning"] = "The program is already running!",

            // ===== MonitorWindow =====
            ["Monitoring"] = "Monitoring",
            ["Back"] = "Back",
            ["ColProcess"] = "Process",
            ["ColPid"] = "PID",
            ["ColLocalPort"] = "Local port",
            ["ColRemote"] = "Remote IP:port",
            ["ColProtocol"] = "Protocol",
            ["ColStatus"] = "Status",
            ["RefreshRateLabel"] = "Refresh rate:",
            ["RefreshFast"] = "Fast (1 sec)",
            ["RefreshModerate"] = "Moderate (5 sec)",
            ["RefreshSlow"] = "Slow (10 sec)",

            // ===== White/Black List =====
            ["Add"] = "Add",
            ["Remove"] = "Remove",
            ["ClearAll"] = "Clear all",
            ["Confirmation"] = "Confirmation",
            ["ConfirmClearWhite"] = "Clear the entire whitelist?",
            ["ConfirmClearBlack"] = "Clear the entire blacklist?",
            ["DialogExeFilter"] = "Executable files (*.exe)|*.exe|All files (*.*)|*.*",
            ["DialogTitleWhite"] = "Select a program to add to the whitelist",
            ["DialogTitleBlack"] = "Select a program to block",

            // ===== SettingsWindow =====
            ["Settings"] = "Settings",
            ["ThemeLabel"] = "Theme:",
            ["ThemeLight"] = "Light",
            ["ThemeDark"] = "Dark",
            ["ThemeSystem"] = "System",
            ["ThemeNeon"] = "Neon",
            ["ThemeGold"] = "Gold",
            ["ThemeSilver"] = "Silver",
            ["ThemeNewYear"] = "New Year",
            ["LanguageLabel"] = "Language:",
            ["AutoStartLabel"] = "Start with Windows",
            ["AutoStartTooltip"] = "The app will start at logon without a UAC prompt.\nUncheck it if you prefer to start it manually.",
            ["RuleApplyFailed"] = "Failed to apply the firewall rule for \"{0}\".\n\nReason: {1}\n\nSee the log for details (\"Open log\" button in Settings).",
            ["PartialFailure"] = "Done, but rules could not be removed for {0} item(s). See the log for details.",
            ["LangRussian"] = "Russian",
            ["LangEnglish"] = "English",
            ["PortRulesTitle"] = "Port rules for programs",
            ["ProgramsLabel"] = "Programs:",
            ["NewProgramTooltip"] = "Enter program name (e.g. chrome.exe)",
            ["AllowedPortsLabel"] = "Allowed ports:",
            ["BlockedPortsLabel"] = "Blocked ports:",
            ["PortInputLabel"] = "Add / remove port:",
            ["PortTooltip"] = "Enter port number (1-65535)",
            ["Allow"] = "Allow",
            ["Block"] = "Block",
            ["Save"] = "Save",
            ["OpenLog"] = "Open log",
            ["LogNotFound"] = "The log file has not been created yet.",
            ["ErrEnterProgram"] = "Enter a program name!",
            ["ErrProgramExists"] = "This program is already in the list!",
            ["ErrSelectProgramRemove"] = "Select a program to remove!",
            ["ErrSelectProgramFirst"] = "Select a program first!",
            ["ConfirmRemoveProgram"] = "Remove program \"{0}\" and all its rules?",
            ["ErrInvalidPort"] = "Enter a valid port number (1-65535)!",
            ["PortNotFound"] = "This port was not found in the rules of the selected program!",
            ["SettingsSaved"] = "Settings saved!",
            ["Error"] = "Error",
            ["Information"] = "Information",

            // ===== AboutWindow =====
            ["About"] = "About",
            ["Version"] = "Version {0}",
            ["Copyright"] = "© 2026 Yaromir. All rights reserved.",
            ["LicenseAbout"] = "Source code is available under the Apache 2.0 license.",
            ["Trademark"] = "Logo and name are trademarks of the author.",

            // ===== PromptWindow =====
            ["NewConnection"] = "New connection",
            ["BlockAndKill"] = "Block and kill",
            ["OnlyOnce"] = "Just this once",
            // ===== Promo codes and theme license =====
            // Raw server error strings are never shown to the user: only neutral texts,
            // identical for every rejection reason.
            ["PromoSectionTitle"] = "Promo codes",
            ["PromoCodeLabel"] = "Promo code:",
            ["PromoCodeTooltip"] = "Enter the promo code you received from the developer and press “Activate”.",
            ["PromoActivate"] = "Activate",
            ["PromoCheckNow"] = "Check now",
            ["PromoCheckCompleted"] = "License check completed.",
            ["PromoNoLicenses"] = "No saved activations.",
            ["PromoBusy"] = "Checking the promo code…",
            ["PromoDeviceIdLabel"] = "Device code:",
            ["PromoDeviceIdTooltip"] = "This code ties the license to this computer. It is not a secret — you can show it to the developer when asking for support.",
            ["Copy"] = "Copy",
            ["PromoDeviceIdCopied"] = "Device code copied.",
            ["PromoTransfer"] = "Enter transfer code",
            ["PromoTransferNotImplemented"] = "Moving a license to another device is not implemented yet. Keep your device code — it will be needed when the feature arrives.",
            ["PromoLastVerified"] = "Last check: {0}.",
            ["PromoExpiresAt"] = "Valid until: {0}.",
            ["PromoGraceLeft"] = "Themes keep working offline for {0} more h.",
            ["PromoStateNotActivated"] = "License not activated: base themes are available.",
            ["PromoStateActive"] = "License is active, extra themes unlocked.",
            ["PromoStateActiveWithinGrace"] = "License active from cache: the server could not be reached.",
            ["PromoStateGraceExhausted"] = "Extra themes are disabled: the license has not been verified for too long. Please connect to the internet.",
            ["PromoStateExpired"] = "The license has expired, extra themes are disabled.",
            ["PromoStateRevoked"] = "The license was revoked, extra themes are disabled.",
            ["PromoStateNotFound"] = "The server did not confirm this activation, extra themes are disabled.",
            ["PromoStateClientError"] = "Could not verify the license because of an application error.",
            ["PromoStateConfigError"] = "License checks are unavailable: the server connection is misconfigured.",
            ["PromoStateRateLimited"] = "The server asked us to wait before checking again.",
            ["PromoStateUnreachable"] = "Cannot reach the license server.",
            ["PromoStateCheckFailed"] = "The last license check failed.",
            ["PromoOkActivated"] = "Promo code activated! Extra themes unlocked.",
            ["PromoOkAlreadyActivated"] = "This promo code is already activated on this device — themes are available.",
            ["PromoErrEmptyCode"] = "Please enter a promo code.",
            ["PromoErrInvalidCharacters"] = "The code contains foreign characters (for example, Cyrillic instead of Latin). Enter it using Latin letters.",
            ["PromoErrInvalidLength"] = "The code is incomplete or too long.",
            ["PromoCodeAmbiguousCharacters"] = "Check the characters: codes never contain I, O, 0 or 1.",
            ["PromoErrInvalidCode"] = "Promo code not found, already used or revoked.",
            ["PromoErrRateLimited"] = "Too many attempts. Please wait {0} seconds.",
            ["PromoErrRejected"] = "The server rejected the activation. Try again later.",
            ["PromoErrServerUnreachable"] = "Could not reach the activation server. Check your connection and try again later.",
            ["PromoErrSaveFailed"] = "The server accepted the promo code, but the license could not be saved on this computer. Please try again.",
            ["PromoErrConfig"] = "Activation is unavailable because of an application settings error. Please contact the developer.",
            ["PromoErrGeneric"] = "Could not activate the promo code. Try again later.",
        };
    }
}
