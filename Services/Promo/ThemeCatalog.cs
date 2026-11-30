using System;
using System.Collections.Generic;
using System.Linq;

namespace Yaromir_Firewall_FINAL1
{
    /// <summary>
    /// Единственный источник правды о том, какие темы доступны пользователю.
    ///
    /// До появления промокодов эта логика была продублирована в трёх местах
    /// (SettingsManager.Load, SettingsWindow.LoadThemeComboBoxItems, MainWindow),
    /// и места эти уже начали расходиться. Теперь правило одно и живёт здесь:
    ///
    ///     тема доступна = базовая ИЛИ разблокирована достижением ИЛИ выдана лицензией
    ///
    /// Требование 7: список тем берётся из ответа сервера, а не хардкодится.
    /// Здесь существует только СООТВЕТСТВИЕ «строковый идентификатор сервера → id темы
    /// в приложении»: выдать тему, которой в приложении нет, физически невозможно,
    /// поэтому неизвестные идентификаторы молча игнорируются (с одной строкой в логе).
    /// </summary>
    public static class ThemeCatalog
    {
        public const int Light = 0;
        public const int Dark = 1;
        public const int System = 2;
        public const int Neon = 3;
        public const int Gold = 4;
        public const int Silver = 5;

        /// <summary>
        /// Праздничная тема. Не выдаётся достижениями и не входит в базовые:
        /// её открывает только лицензия (сервер присылает строку «New year»).
        /// </summary>
        public const int NewYear = 6;

        /// <summary>Тема, на которую откатываемся, если текущая стала недоступна.</summary>
        public const int Fallback = System;

        /// <summary>Темы, доступные всегда и всем.</summary>
        private static readonly int[] AlwaysAvailable = { Light, Dark, System, Neon };

        /// <summary>Строковые идентификаторы сервера → id тем приложения.</summary>
        private static readonly Dictionary<string, int> ServerIdMap =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["light"] = Light,
                ["dark"] = Dark,
                ["system"] = System,
                ["neon"] = Neon,
                ["gold"] = Gold,
                ["silver"] = Silver,

                // Сервер присылает именно «New year»; сравнение нечувствительно к регистру
                ["new year"] = NewYear
            };

        /// <summary>Тема, которая разблокируется достижением (0 = не привязана к достижению).</summary>
        private static readonly Dictionary<int, string> AchievementGate = new Dictionary<int, string>
        {
            [Gold] = AchievementFlags.Version1_0,
            [Silver] = AchievementFlags.Version2_0
        };

        /// <summary>
        /// Преобразует идентификаторы тем из ответа сервера в id приложения.
        /// Неизвестные идентификаторы отбрасываются: сервер может выдать новую тему
        /// раньше, чем выйдет обновление приложения, — это не ошибка.
        /// </summary>
        public static List<int> MapServerThemes(IEnumerable<string>? serverThemeIds)
        {
            var result = new List<int>();

            if (serverThemeIds == null)
                return result;

            var unknown = new List<string>();

            foreach (var raw in serverThemeIds)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                if (ServerIdMap.TryGetValue(raw.Trim(), out int themeId))
                {
                    if (!result.Contains(themeId))
                        result.Add(themeId);
                }
                else
                {
                    unknown.Add(raw.Trim());
                }
            }

            if (unknown.Count > 0)
            {
                // Молча для пользователя, но видно в логе — иначе новую тему сервера
                // будут искать как баг приложения.
                AppLog.Info($"Лицензия содержит неизвестные приложению темы: {string.Join(", ", unknown)}. " +
                            $"Они проигнорированы (появятся после обновления приложения).");
            }

            return result;
        }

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

        /// <summary>
        /// Ключ локализации для названия темы. Позволяет строить список тем
        /// из GetAvailableThemes(), не переписывая switch с именами в каждом окне.
        /// </summary>
        public static string DisplayNameKey(int themeId)
        {
            return DisplayKeyMap.TryGetValue(themeId, out string? key) && key != null
                ? key
                : "Theme" + themeId;
        }

        /// <summary>
        /// Разблокирована ли тема достижением. ВАЖНО: тема БЕЗ достижения в воротах
        /// возвращает false — иначе любая новая премиум-тема (например «Новый год»)
        /// оказывалась бы доступна всем сразу, минуя лицензию.
        /// Базовые темы проверяются отдельно через AlwaysAvailable.
        /// </summary>
        public static bool IsUnlockedByAchievement(int themeId)
        {
            return AchievementGate.TryGetValue(themeId, out string? flagKey) && flagKey != null
                && AchievementFlags.Get(flagKey);
        }

        /// <summary>
        /// Полный список доступных тем в порядке возрастания.
        /// </summary>
        /// <param name="licensedThemes">Темы из действующей лицензии (пусто, если лицензии нет).</param>
        public static List<int> GetAvailableThemes(IEnumerable<int>? licensedThemes)
        {
            var set = new HashSet<int>();

            foreach (int id in AlwaysAvailable)
                set.Add(id);

            foreach (var gate in AchievementGate)
            {
                if (AchievementFlags.Get(gate.Value))
                    set.Add(gate.Key);
            }

            if (licensedThemes != null)
            {
                foreach (int id in licensedThemes)
                    set.Add(id);
            }

            return set.OrderBy(x => x).ToList();
        }

        /// <summary>
        /// Проверяет сохранённую тему и возвращает её же, если она доступна,
        /// иначе — системную. Единая точка: раньше три разных места в коде
        /// делали такую проверку по-своему и уже начали расходиться.
        /// </summary>
        public static int Sanitize(int themeId)
        {
            return IsThemeAvailable(themeId, LicenseManager.GrantedThemeIdsFromDisk())
                ? themeId
                : Fallback;
        }

        /// <summary>Тема доступна пользователю прямо сейчас?</summary>
        public static bool IsThemeAvailable(int themeId, IEnumerable<int>? licensedThemes)
        {
            if (AlwaysAvailable.Contains(themeId))
                return true;

            if (IsUnlockedByAchievement(themeId))
                return true;

            return licensedThemes != null && licensedThemes.Contains(themeId);
        }
    }
}
