using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yaromir_Firewall_FINAL1
{
    /// <summary>
    /// Состояние лицензии, которое хранится локально после успешной активации.
    /// Структура — ровно та, что задана в ТЗ (внутри защищённого контейнера).
    ///
    /// ВАЖНО: сам промокод здесь НЕ хранится и не хранится нигде ещё (требование 2).
    /// После успешной активации он не нужен: роль доказательства играет activation_id.
    /// </summary>
    public sealed class LicenseState
    {
        [JsonPropertyName("device_id")]
        public string DeviceId { get; set; } = string.Empty;

        [JsonPropertyName("activation")]
        public ActivationInfo? Activation { get; set; }
    }

    public sealed class ActivationInfo
    {
        [JsonPropertyName("activation_id")]
        public string ActivationId { get; set; } = string.Empty;

        /// <summary>Строковые идентификаторы тем ровно как их прислал сервер. Не хардкод.</summary>
        [JsonPropertyName("themes")]
        public List<string> Themes { get; set; } = new List<string>();

        [JsonPropertyName("expires_at")]
        [JsonConverter(typeof(TolerantDateTimeOffsetConverter))]
        public DateTimeOffset? ExpiresAt { get; set; }

        /// <summary>Момент последней УСПЕШНОЙ проверки на сервере. Основа offline-grace.</summary>
        [JsonPropertyName("last_verified_utc")]
        public DateTimeOffset? LastVerifiedUtc { get; set; }
    }

    /// <summary>
    /// Защищённое хранилище лицензии: JSON, зашифрованный DPAPI (требование 2).
    ///
    /// Почему LocalMachine, а не CurrentUser: лицензия привязана к device_id, то есть
    /// к установке/машине, а не к учётной записи. При CurrentUser смена пользователя
    /// или вход другого администратора «теряла» бы лицензию, хотя устройство то же самое.
    ///
    /// Никакого флага «premium=true» здесь нет намеренно: признак доступности тем
    /// всегда ВЫЧИСЛЯЕТСЯ из activation_id + themes + expires_at + last_verified_utc.
    /// Переписать один байт «0» на «1» не получится — DPAPI-контейнер при этом не расшифруется.
    /// </summary>
    public static class LicenseStore
    {
        private static readonly string LicensePath = AppPaths.InProgramData("license.bin");
        private static readonly string CorruptPath = AppPaths.InProgramData("license.corrupt.bin");

        // Дополнительная энтропия DPAPI: привязывает контейнер к нашему приложению.
        private static readonly byte[] Entropy =
            Encoding.UTF8.GetBytes("YaromirFirewall.License.v1");

        private static readonly object Gate = new object();

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        /// <summary>Есть ли вообще какой-то контейнер на диске (без расшифровки).</summary>
        public static bool Exists => File.Exists(LicensePath);

        public static LicenseState? Load()
        {
            lock (Gate)
            {
                try
                {
                    if (!File.Exists(LicensePath))
                        return null;

                    byte[] encrypted = File.ReadAllBytes(LicensePath);
                    if (encrypted.Length == 0)
                    {
                        AppLog.Warn("Файл лицензии пуст — считаем, что активации нет.");
                        Quarantine();
                        return null;
                    }

                    byte[] plain;
                    try
                    {
                        plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.LocalMachine);
                    }
                    catch (CryptographicException ex)
                    {
                        // Типичные причины: файл скопирован с другой машины, переустановка Windows,
                        // ручная правка байтов. Лицензия в таком случае недействительна.
                        AppLog.Warn($"Контейнер лицензии не расшифровался ({ex.Message}). " +
                                    $"Файл перемещён в license.corrupt.bin, активация отсутствует.");
                        Quarantine();
                        return null;
                    }

                    var state = JsonSerializer.Deserialize<LicenseState>(plain, JsonOptions);

                    if (state?.Activation == null || string.IsNullOrWhiteSpace(state.Activation.ActivationId))
                    {
                        AppLog.Warn("Контейнер лицензии расшифрован, но не содержит activation_id — игнорируем.");
                        return null;
                    }

                    // Контейнер с чужим device_id — это копия лицензии с другого устройства.
                    // Миграция между устройствами в этой версии намеренно не реализована (требование 11).
                    string currentDevice = DeviceIdentity.Get();
                    if (!string.IsNullOrWhiteSpace(state.DeviceId) &&
                        !string.Equals(state.DeviceId, currentDevice, StringComparison.OrdinalIgnoreCase))
                    {
                        AppLog.Warn($"device_id в лицензии (…{DeviceIdentity.Mask(state.DeviceId)}) не совпадает с " +
                                    $"device_id этого устройства (…{DeviceIdentity.Mask(currentDevice)}). " +
                                    $"Перенос лицензий пока не поддерживается — активация проигнорирована.");
                        return null;
                    }

                    return state;
                }
                catch (Exception ex)
                {
                    AppLog.Error("Чтение лицензии", ex);
                    return null;
                }
            }
        }

        public static bool Save(LicenseState state)
        {
            lock (Gate)
            {
                try
                {
                    AppPaths.EnsureProgramDataFolder();

                    byte[] plain = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
                    byte[] encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.LocalMachine);

                    string tmp = LicensePath + ".tmp";
                    File.WriteAllBytes(tmp, encrypted);
                    File.Move(tmp, LicensePath, overwrite: true);

                    return true;
                }
                catch (Exception ex)
                {
                    AppLog.Error("Сохранение лицензии", ex);
                    return false;
                }
            }
        }

        /// <summary>Удалить лицензию (отзыв, истечение срока, not_found).</summary>
        public static void Clear()
        {
            lock (Gate)
            {
                try
                {
                    if (File.Exists(LicensePath))
                        File.Delete(LicensePath);
                }
                catch (Exception ex)
                {
                    AppLog.Error("Удаление лицензии", ex);
                }
            }
        }

        /// <summary>
        /// Откатывает состояние до «не активировано», но сохраняет сам контейнер,
        /// чтобы пользователь не потерял activation_id при временных проблемах сети.
        /// Использовать только когда сервер явно сказал, что активация мертва.
        /// </summary>
        public static bool MarkUnverified()
        {
            var state = Load();
            if (state?.Activation == null)
                return false;

            state.Activation.LastVerifiedUtc = null;
            return Save(state);
        }

        private static void Quarantine()
        {
            try
            {
                if (File.Exists(CorruptPath))
                    File.Delete(CorruptPath);

                if (File.Exists(LicensePath))
                    File.Move(LicensePath, CorruptPath);
            }
            catch (Exception ex)
            {
                AppLog.Error("Карантин файла лицензии", ex);
            }
        }

        /// <summary>
        /// Псевдоним activation_id для логов: первые 8 символов SHA-256.
        /// Позволяет сопоставить записи лога с записью на сервере, не раскрывая
        /// сам идентификатор (требование 10).
        /// </summary>
        public static string MaskActivationId(string? activationId)
        {
            if (string.IsNullOrWhiteSpace(activationId))
                return "нет";

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(activationId));
            return Convert.ToHexString(hash).Substring(0, 8).ToLowerInvariant();
        }

        /// <summary>Нормализованный список тем (без дублей, без пустых).</summary>
        public static List<string> NormalizeThemes(IEnumerable<string>? themes)
        {
            if (themes == null)
                return new List<string>();

            return themes
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static string FormatUtc(DateTimeOffset value) =>
            value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
    }
}
