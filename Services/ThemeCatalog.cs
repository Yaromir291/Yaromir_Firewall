using System;
using System.Collections.Generic;
using System.Linq;

namespace Yaromir_Firewall_FINAL1
{
    /// <summary>
    /// Каталог тем приложения. Все темы доступны всем пользователям без ограничений:
    /// достижения и промокоды удалены (серверная часть больше не работает).
    /// </summary>
    public static class ThemeCatalog
    {
        public const int Light = 0;
        public const int Dark = 1;
        public const int System = 2;
        public const int Neon = 3;
        public const int Gold = 4;
        public const int Silver = 5;
        public const int NewYear = 6;

        /// <summary>Тема, на которую откатываемся, если сохранённая не существует.</summary>
        public const int Fallback = System;

        private static readonly int[] AllThemes = { Light, Dark, System, Neon, Gold, Silver, NewYear };

        /// <summary>id темы → ключ локализации её названия.</summary>
        private static readonly Dictionary<int, string> DisplayKeyMap = new Dictionary<int, string>
        {
            [Light] = "ThemeLight",
            [Dark] = "ThemeDark",
            [System] = "ThemeSystem",
            [Neon] = "ThemeNeon",
            [Gold] = "ThemeGold",
            [Silver] = "ThemeSilver",
            [NewYear] = "ThemeNewYear"
        };

        /// <summary>Ключ локализации для названия темы.</summary>
        public static string DisplayNameKey(int themeId)
        {
            return DisplayKeyMap.TryGetValue(themeId, out string? key) && key != null
                ? key
                : "Theme" + themeId;
        }

        /// <summary>Все темы в порядке возрастания id.</summary>
        public static List<int> GetAvailableThemes()
        {
            return AllThemes.ToList();
        }

        /// <summary>Существует ли такая тема в приложении.</summary>
        public static bool IsThemeAvailable(int themeId)
        {
            return AllThemes.Contains(themeId);
        }

        /// <summary>Возвращает сохранённую тему, если она существует, иначе — системную.</summary>
        public static int Sanitize(int themeId)
        {
            return IsThemeAvailable(themeId) ? themeId : Fallback;
        }
    }
}
