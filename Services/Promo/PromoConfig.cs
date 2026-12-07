using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yaromir_Firewall_FINAL1
{
    /// <summary>
    /// Конфигурация клиентской части промокодов (требование 8).
    ///
    /// Читается из файла; отсутствующие или битые значения заменяются значениями
    /// по умолчанию, поэтому частично заполненный конфиг работоспособен.
    /// Порядок поиска файла:
    ///   1. %ProgramData%\Yaromir_Firewall\promo_config.json  (общий для машины, правится админом)
    ///   2. &lt;папка с .exe&gt;\promo_config.json               (поставляется вместе со сборкой)
    ///   3. ничего не найдено — встроенные значения по умолчанию
    /// </summary>
    public sealed class PromoConfig
    {
        // ===== Значения по умолчанию (ровно те, что заданы в ТЗ) =====
        public const string DefaultBaseUrl = "https://promo-api.yaromir-firewall.workers.dev";
        public const string DefaultActivatePath = "/api/v1/promo/activate";
        public const string DefaultStatusPath = "/api/v1/promo/status";
        public const string DefaultAppId = "my-firewall";
        public const int DefaultTimeoutMs = 12000;
        public const int DefaultRetryCount = 4;
        public const int DefaultRetryDelayMs = 800;
        public const int DefaultRevalidateIntervalHours = 24;
        public const int DefaultOfflineGraceHours = 72;

        /// <summary>Диагностический маршрут. В конфиг-файл не выносится, но переопределяем.</summary>
        public const string DefaultHealthPath = "/health";

        [JsonPropertyName("base_url")]
        public string BaseUrl { get; set; } = DefaultBaseUrl;

        [JsonPropertyName("activate_path")]
        public string ActivatePath { get; set; } = DefaultActivatePath;

        [JsonPropertyName("status_path")]
        public string StatusPath { get; set; } = DefaultStatusPath;

        [JsonPropertyName("health_path")]
        public string HealthPath { get; set; } = DefaultHealthPath;

        [JsonPropertyName("app_id")]
        public string AppId { get; set; } = DefaultAppId;

        [JsonPropertyName("timeout_ms")]
        public int TimeoutMs { get; set; } = DefaultTimeoutMs;

        [JsonPropertyName("retry_count")]
        public int RetryCount { get; set; } = DefaultRetryCount;

        [JsonPropertyName("retry_delay_ms")]
        public int RetryDelayMs { get; set; } = DefaultRetryDelayMs;

        [JsonPropertyName("revalidate_interval_hours")]
        public int RevalidateIntervalHours { get; set; } = DefaultRevalidateIntervalHours;

        [JsonPropertyName("offline_grace_hours")]
        public int OfflineGraceHours { get; set; } = DefaultOfflineGraceHours;

        /// <summary>Откуда фактически прочитан конфиг — попадает в лог при старте.</summary>
        [JsonIgnore]
        public string Source { get; private set; } = "defaults";

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private static readonly Lazy<PromoConfig> SharedLazy =
            new Lazy<PromoConfig>(Load, System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);

        /// <summary>Единственный конфиг на всё приложение (чтобы не читать файл по десять раз).</summary>
        public static PromoConfig Shared => SharedLazy.Value;

        public static PromoConfig Load()
        {
            var candidates = new[]
            {
                Path.Combine(AppPaths.ProgramDataFolder, "promo_config.json"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "promo_config.json")
            };

            foreach (var path in candidates)
            {
                try
                {
                    if (!File.Exists(path))
                        continue;

                    var json = File.ReadAllText(path);
                    var cfg = JsonSerializer.Deserialize<PromoConfig>(json, JsonOptions);

                    if (cfg != null)
                    {
                        cfg.Source = path;
                        cfg.Normalize();
#if !DEBUG
                        if (!string.Equals(cfg.BaseUrl, DefaultBaseUrl, StringComparison.OrdinalIgnoreCase))
                        {
                            AppLog.Warn($"В релизе обнаружен переопределённый base_url в {path}; используется зашитый адрес.");
                            cfg.BaseUrl = DefaultBaseUrl;
                        }
#endif
                        AppLog.Info($"Конфиг промокодов загружен из {path} (хост: {cfg.Host})");
                        return cfg;
                    }
                }
                catch (Exception ex)
                {
                    // Битый конфиг не должен мешать запуску приложения — работаем на дефолтах.
                    AppLog.Error($"Чтение конфига промокодов {path}, работаем на значениях по умолчанию", ex);
                }
            }

            var fallback = new PromoConfig();
            fallback.Normalize();
            AppLog.Info($"Конфиг промокодов не найден — используются значения по умолчанию (хост: {fallback.Host})");
            return fallback;
        }

        /// <summary>
        /// Приводит значения к рабочим диапазонам. Защита от опечатки в конфиге:
        /// timeout_ms=12 заставил бы каждый запрос падать по таймауту и уходить в ретраи.
        /// </summary>
        private void Normalize()
        {
            BaseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? DefaultBaseUrl : BaseUrl.TrimEnd('/');
            ActivatePath = NormalizePath(ActivatePath, DefaultActivatePath);
            StatusPath = NormalizePath(StatusPath, DefaultStatusPath);
            HealthPath = NormalizePath(HealthPath, DefaultHealthPath);
            AppId = string.IsNullOrWhiteSpace(AppId) ? DefaultAppId : AppId.Trim();

            TimeoutMs = Clamp(TimeoutMs, 1000, 120000, DefaultTimeoutMs, nameof(TimeoutMs));
            RetryCount = Clamp(RetryCount, 0, 8, DefaultRetryCount, nameof(RetryCount));
            RetryDelayMs = Clamp(RetryDelayMs, 100, 60000, DefaultRetryDelayMs, nameof(RetryDelayMs));
            RevalidateIntervalHours = Clamp(RevalidateIntervalHours, 1, 24 * 30, DefaultRevalidateIntervalHours, nameof(RevalidateIntervalHours));
            OfflineGraceHours = Clamp(OfflineGraceHours, 0, 24 * 365, DefaultOfflineGraceHours, nameof(OfflineGraceHours));
        }

        private static string NormalizePath(string? value, string fallback)
        {
            if (string.IsNullOrWhiteSpace(value))
                return fallback;

            value = value.Trim();
            if (!value.StartsWith("/"))
                value = "/" + value;

            // Жёсткий барьер требования «НЕ ДОЛЖНЫ вызываться /admin/*».
            // Административные маршруты недоступны клиенту на уровне конфига.
            if (value.StartsWith("/admin", StringComparison.OrdinalIgnoreCase))
            {
                AppLog.Warn($"Путь \"{value}\" в конфиге отклонён: клиенту запрещены маршруты /admin/*. Взят {fallback}.");
                return fallback;
            }

            return value;
        }

        private int Clamp(int value, int min, int max, int fallback, string name)
        {
            if (value < min || value > max)
            {
                AppLog.Warn($"{name}={value} вне диапазона [{min}..{max}] — использовано {fallback}");
                return fallback;
            }

            return value;
        }

        /// <summary>Только хост — для логов, без путей.</summary>
        [JsonIgnore]
        public string Host
        {
            get
            {
                try { return new Uri(BaseUrl).Host; }
                catch { return "<некорректный base_url>"; }
            }
        }

        /// <summary>
        /// Требование безопасности: device_id уходит на сервер, значит только HTTPS.
        /// Если в конфиге http — запросы не выполняются вовсе.
        /// </summary>
        public bool TryGetAbsoluteUri(string path, out Uri? uri)
        {
            uri = null;

            if (!Uri.TryCreate(BaseUrl + path, UriKind.Absolute, out var result))
            {
                AppLog.Warn($"Не удалось собрать URI из base_url=\"{BaseUrl}\" и path=\"{path}\"");
                return false;
            }

            if (result.Scheme != Uri.UriSchemeHttps)
            {
                AppLog.Warn($"Отказ: base_url использует схему \"{result.Scheme}\". Для передачи device_id разрешён только https.");
                return false;
            }

            uri = result;
            return true;
        }
    }

    /// <summary>Общие пути приложения (единая точка, чтобы не дублировать Path.Combine).</summary>
    internal static class AppPaths
    {
        public static readonly string ProgramDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Yaromir_Firewall");

        public static string InProgramData(string fileName) => Path.Combine(ProgramDataFolder, fileName);

        public static void EnsureProgramDataFolder()
        {
            try
            {
                if (!Directory.Exists(ProgramDataFolder))
                    Directory.CreateDirectory(ProgramDataFolder);
            }
            catch (Exception ex)
            {
                AppLog.Error("Создание папки %ProgramData%\\Yaromir_Firewall", ex);
            }
        }
    }
}
