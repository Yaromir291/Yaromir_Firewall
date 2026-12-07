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
    public sealed class LicenseState
    {
        [JsonPropertyName("device_id")]
        public string DeviceId { get; set; } = string.Empty;

        [JsonPropertyName("activations")]
        public List<ActivationInfo> Activations { get; set; } = new List<ActivationInfo>();

        // Старое поле оставлено только для миграции контейнеров версии 2.0/2.1.
        [JsonPropertyName("activation")]
        public ActivationInfo? LegacyActivation { get; set; }
    }

    public sealed class ActivationInfo
    {
        [JsonPropertyName("activation_id")]
        public string ActivationId { get; set; } = string.Empty;

        [JsonPropertyName("code_suffix")]
        public string CodeSuffix { get; set; } = "----";

        [JsonPropertyName("themes")]
        public List<string> Themes { get; set; } = new List<string>();

        [JsonPropertyName("expires_at")]
        [JsonConverter(typeof(TolerantDateTimeOffsetConverter))]
        public DateTimeOffset? ExpiresAt { get; set; }

        [JsonPropertyName("last_verified_utc")]
        public DateTimeOffset? LastVerifiedUtc { get; set; }

        [JsonPropertyName("state")]
        public string State { get; set; } = "unknown";
    }

    public static class LicenseStore
    {
        private static readonly string LicensePath = AppPaths.InProgramData("license.bin");
        private static readonly string CorruptPath = AppPaths.InProgramData("license.corrupt.bin");
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("YaromirFirewall.License.v1");
        private static readonly object Gate = new object();

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        public static bool Exists => File.Exists(LicensePath);

        public static LicenseState? Load()
        {
            lock (Gate)
            {
                try
                {
                    if (!File.Exists(LicensePath)) return null;
                    byte[] encrypted = File.ReadAllBytes(LicensePath);
                    if (encrypted.Length == 0) { Quarantine(); return null; }

                    byte[] plain;
                    try { plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.LocalMachine); }
                    catch (CryptographicException ex)
                    {
                        AppLog.Warn($"Контейнер лицензии не расшифровался ({ex.Message}). Файл перемещён в карантин.");
                        Quarantine();
                        return null;
                    }

                    var state = JsonSerializer.Deserialize<LicenseState>(plain, JsonOptions);
                    if (state == null) return null;

                    if (state.Activations == null) state.Activations = new List<ActivationInfo>();
                    if (state.Activations.Count == 0 && state.LegacyActivation != null)
                    {
                        state.Activations.Add(state.LegacyActivation);
                        state.LegacyActivation = null;
                        AppLog.Info("Старый формат лицензии мигрирован в список активаций.");
                    }

                    string currentDevice = DeviceIdentity.Get();
                    if (!string.IsNullOrWhiteSpace(state.DeviceId) &&
                        !string.Equals(state.DeviceId, currentDevice, StringComparison.OrdinalIgnoreCase))
                    {
                        AppLog.Warn("device_id в контейнере лицензии не совпадает с текущим устройством — активации проигнорированы.");
                        return null;
                    }

                    state.DeviceId = currentDevice;
                    state.Activations = state.Activations
                        .Where(a => a != null && !string.IsNullOrWhiteSpace(a.ActivationId))
                        .ToList();
                    return state.Activations.Count == 0 ? null : state;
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
                    state.LegacyActivation = null;
                    byte[] plain = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
                    byte[] encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.LocalMachine);
                    string tmp = LicensePath + ".tmp";
                    File.WriteAllBytes(tmp, encrypted);
                    File.Move(tmp, LicensePath, overwrite: true);
                    return true;
                }
                catch (Exception ex) { AppLog.Error("Сохранение лицензии", ex); return false; }
            }
        }

        public static void Clear()
        {
            lock (Gate)
            {
                try { if (File.Exists(LicensePath)) File.Delete(LicensePath); }
                catch (Exception ex) { AppLog.Error("Удаление лицензии", ex); }
            }
        }

        public static string MaskActivationId(string? activationId)
        {
            if (string.IsNullOrWhiteSpace(activationId)) return "нет";
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(activationId));
            return Convert.ToHexString(hash).Substring(0, 8).ToLowerInvariant();
        }

        public static List<string> NormalizeThemes(IEnumerable<string>? themes) => themes == null
            ? new List<string>()
            : themes.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        public static string FormatUtc(DateTimeOffset value) =>
            value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);

        private static void Quarantine()
        {
            try
            {
                if (File.Exists(CorruptPath)) File.Delete(CorruptPath);
                if (File.Exists(LicensePath)) File.Move(LicensePath, CorruptPath);
            }
            catch (Exception ex) { AppLog.Error("Карантин файла лицензии", ex); }
        }
    }
}
