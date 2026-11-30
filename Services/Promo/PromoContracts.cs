using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yaromir_Firewall_FINAL1
{
    // ==================================================================================
    //  DTO контракта сервера. Имена полей — ровно snake_case, как в спецификации.
    //  Никаких собственных имён: клиент не имеет права менять контракт.
    // ==================================================================================

    /// <summary>POST /api/v1/promo/activate — тело запроса.</summary>
    public sealed class ActivateRequest
    {
        /// <summary>Код ровно как ввёл пользователь: нормализацией занимается сервер.</summary>
        [JsonPropertyName("code")]
        public string Code { get; set; } = string.Empty;

        [JsonPropertyName("device_id")]
        public string DeviceId { get; set; } = string.Empty;

        [JsonPropertyName("app")]
        public string App { get; set; } = string.Empty;

        /// <summary>Версия сборки (берётся из метаданных приложения).</summary>
        [JsonPropertyName("app_version")]
        public string AppVersion { get; set; } = string.Empty;
    }

    /// <summary>POST /api/v1/promo/status — тело запроса.</summary>
    public sealed class StatusRequest
    {
        [JsonPropertyName("activation_id")]
        public string ActivationId { get; set; } = string.Empty;

        [JsonPropertyName("device_id")]
        public string DeviceId { get; set; } = string.Empty;
    }

    /// <summary>Ответ активации (200).</summary>
    public sealed class ActivateResponse
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("activation_id")]
        public string? ActivationId { get; set; }

        [JsonPropertyName("themes")]
        public List<string>? Themes { get; set; }

        [JsonPropertyName("expires_at")]
        [JsonConverter(typeof(TolerantDateTimeOffsetConverter))]
        public DateTimeOffset? ExpiresAt { get; set; }

        /// <summary>
        /// Повторная активация на том же device_id (переустановка).
        /// По ТЗ трактуется как УСПЕХ: код при этом повторно не сгорает.
        /// </summary>
        [JsonPropertyName("already_activated")]
        public bool AlreadyActivated { get; set; }
    }

    /// <summary>Ответ проверки статуса (200 / 403 / 404).</summary>
    public sealed class StatusResponse
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("active")]
        public bool Active { get; set; }

        [JsonPropertyName("themes")]
        public List<string>? Themes { get; set; }

        [JsonPropertyName("expires_at")]
        [JsonConverter(typeof(TolerantDateTimeOffsetConverter))]
        public DateTimeOffset? ExpiresAt { get; set; }

        [JsonPropertyName("error")]
        public string? Error { get; set; }
    }

    /// <summary>Унифицированный ответ с ошибкой (400/403/404/409/429).</summary>
    public sealed class ErrorResponse
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("error")]
        public string? Error { get; set; }

        [JsonPropertyName("active")]
        public bool? Active { get; set; }
    }

    /// <summary>Ответ /health.</summary>
    public sealed class HealthResponse
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }
    }

    // ==================================================================================
    //  expires_at: в контракте показан null, но формат непустого значения сервером
    //  не зафиксирован жёстко. Чтобы «200 с нераспарсенным телом» (а это по ТЗ
    //  считается поводом для повторов) не возник из-за формата даты, читаем поле
    //  терпимо: ISO-8601 строка, epoch-секунды или epoch-миллисекунды.
    // ==================================================================================

    public sealed class TolerantDateTimeOffsetConverter : JsonConverter<DateTimeOffset?>
    {
        public override DateTimeOffset? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.Null:
                    return null;

                case JsonTokenType.String:
                {
                    var text = reader.GetString();
                    if (string.IsNullOrWhiteSpace(text))
                        return null;

                    if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
                        return parsed;

                    // Число строкой ("1767225599") — тоже допустимый вариант epoch
                    if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var asNumber))
                        return FromEpoch(asNumber);

                    throw new JsonException($"expires_at: нераспознанный формат даты \"{text}\"");
                }

                case JsonTokenType.Number:
                    return FromEpoch(reader.GetInt64());

                default:
                    throw new JsonException($"expires_at: неожиданный тип токена {reader.TokenType}");
            }
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset? value, JsonSerializerOptions options)
        {
            if (value.HasValue)
                writer.WriteStringValue(value.Value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
            else
                writer.WriteNullValue();
        }

        private static DateTimeOffset FromEpoch(long number)
        {
            // Эвристика: значения больше 1e12 — миллисекунды, иначе секунды.
            return number > 100_000_000_000L
                ? DateTimeOffset.FromUnixTimeMilliseconds(number)
                : DateTimeOffset.FromUnixTimeSeconds(number);
        }
    }
}
