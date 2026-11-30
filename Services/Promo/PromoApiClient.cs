using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Yaromir_Firewall_FINAL1
{
    /// <summary>Исход обращения к серверу — то, на основании чего принимаются решения.</summary>
    public enum PromoOutcome
    {
        /// <summary>200 и тело успешно разобрано.</summary>
        Success,

        /// <summary>400 — некорректный запрос. Баг клиента: логируем, пользователю не показываем.</summary>
        BadRequest,

        /// <summary>403 с телом НАШЕГО контракта (revoked / expired).</summary>
        Forbidden,

        /// <summary>404 с телом НАШЕГО контракта (invalid_used_revoked_or_expired / not_found).</summary>
        NotFound,

        /// <summary>409 activation_conflict — разрешается одним тихим повтором.</summary>
        Conflict,

        /// <summary>429 rate_limited — пауза ровно из Retry-After.</summary>
        RateLimited,

        /// <summary>5xx — повтор с экспоненциальной задержкой.</summary>
        ServerError,

        /// <summary>Сетевая ошибка (нет связи, DNS, сброс соединения) — повтор.</summary>
        NetworkError,

        /// <summary>Превышен таймаут запроса — повтор.</summary>
        Timeout,

        /// <summary>200, но тело не распарсилось как JSON — по ТЗ это повод для повтора.</summary>
        UnparseableBody,

        /// <summary>
        /// Ответ пришёл, но это НЕ наш контракт: страница Cloudflare (например, error 1010),
        /// прокси, captive-portal, WAF. Повторяемо, и главное — это НЕ «отзыв лицензии».
        /// </summary>
        UnexpectedResponse,

        /// <summary>Конфигурация не позволяет выполнить запрос (например, base_url не https).</summary>
        InvalidConfiguration
    }

    public sealed class PromoApiResponse<T>
    {
        public PromoOutcome Outcome { get; init; }
        public int StatusCode { get; init; }

        /// <summary>Разобранное тело (только при Outcome == Success).</summary>
        public T? Body { get; init; }

        /// <summary>Поле error из ответа сервера. Только для лога, пользователю не показывается.</summary>
        public string? ServerError { get; init; }

        /// <summary>Сколько попыток потребовалось.</summary>
        public int Attempts { get; init; }

        /// <summary>Значение заголовка Retry-After в секундах (0, если заголовка нет).</summary>
        public double RetryAfterSeconds { get; init; }

        public bool IsSuccess => Outcome == PromoOutcome.Success && Body != null;
    }

    /// <summary>
    /// Единственный HTTP-клиент приложения (требование 5).
    ///
    /// Ключевые решения и почему они именно такие:
    ///
    /// • User-Agent ОБЯЗАТЕЛЬНО задан. Проверено на живом сервере: запрос без этого
    ///   заголовка Cloudflare отсекает на границе с «403 error code: 1010», и это
    ///   выглядит как «сервер недоступен». HttpClient по умолчанию User-Agent не шлёт.
    ///
    /// • HTTP/1.1 закрепляется жёстко (RequestVersionExact) — HTTP/2 не включаем,
    ///   необходимости в нём нет, а поведение на промежуточных прокси предсказуемее.
    ///
    /// • Таймаут 12 000 мс задан явно: без него наблюдались подвесы соединения до ~19 с,
    ///   что в модальном сценарии активации выглядит как зависший интерфейс.
    ///
    /// • Статус 403 трактуется как «отзыв/истечение» ТОЛЬКО если тело разобралось как
    ///   наш контракт. Иначе это ответ границы (WAF/1010/прокси) — он повторяем и
    ///   не имеет права отключать пользователю темы.
    /// </summary>
    public sealed class PromoApiClient
    {
        private static readonly Lazy<PromoApiClient> LazyInstance =
            new Lazy<PromoApiClient>(() => new PromoApiClient(), LazyThreadSafetyMode.ExecutionAndPublication);

        public static PromoApiClient Instance => LazyInstance.Value;

        private readonly HttpClient _http;
        private readonly PromoConfig _config;
        private readonly JsonSerializerOptions _json;

        /// <summary>Сообщает в UI о ходе повторов: «повтор 2 из 4».</summary>
        public event Action<string>? Progress;

        // Максимальная пауза на 429. Retry-After уважаем буквально, но бесконечно
        // держать пользователя в модальном ожидании нельзя — порог фиксируем и логируем.
        private static readonly TimeSpan MaxRetryAfterWait = TimeSpan.FromSeconds(60);

        private PromoApiClient()
        {
            _config = PromoConfig.Shared;
            _json = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            };

            var handler = new SocketsHttpHandler
            {
                // TLS 1.2+ включаем явно (требование 5).
                // У SocketsHttpHandler нет свойства SslProtocols — оно живёт в SslOptions.
                SslOptions = new System.Net.Security.SslClientAuthenticationOptions
                {
                    EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 |
                                          System.Security.Authentication.SslProtocols.Tls13
                },

                // Домен может переехать — не держим соединение вечно
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                MaxConnectionsPerServer = 4,
                AllowAutoRedirect = false,   // редирект на API-вызове — признак перехвата, лучше увидеть
                UseCookies = false,          // состояние не нужно
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };

            _http = new HttpClient(handler, disposeHandler: true)
            {
                // Явный таймаут на ОДНУ попытку; повторы идут отдельными вызовами SendAsync
                Timeout = TimeSpan.FromMilliseconds(_config.TimeoutMs)
            };

            // User-Agent — см. комментарий к классу. Без него Cloudflare отвечает 1010.
            string userAgent = $"YaromirFirewall/{SettingsManager.CurrentVersion} ({_config.AppId})";
            _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent);
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            AppLog.Info($"PromoApiClient готов: host={_config.Host}, timeout={_config.TimeoutMs} мс, " +
                        $"попыток={_config.RetryCount}, backoff={_config.RetryDelayMs} мс, UA=«{userAgent}»");
        }

        public PromoConfig Config => _config;

        // =====================================================================================
        //  Публичные операции
        // =====================================================================================

        /// <summary>Диагностика доступности сервера. GET /health, без повторов.</summary>
        public async Task<PromoApiResponse<HealthResponse>> CheckHealthAsync(CancellationToken ct = default)
        {
            if (!_config.TryGetAbsoluteUri(_config.HealthPath, out var uri) || uri == null)
                return Fail<HealthResponse>(PromoOutcome.InvalidConfiguration, 0);

            var response = await SendOnceAsync<HealthResponse>(uri, null, "health", ct).ConfigureAwait(false);

            // Health не повторяется, но число попыток должно быть честным:
            // без этого в логе/диагностике было 0 попыток при одном реальном запросе.
            return WithAttempts(response, 1);
        }

        /// <summary>POST /api/v1/promo/activate</summary>
        public Task<PromoApiResponse<ActivateResponse>> ActivateAsync(
            string code, string deviceId, string appVersion, CancellationToken ct = default)
        {
            if (!_config.TryGetAbsoluteUri(_config.ActivatePath, out var uri) || uri == null)
                return Task.FromResult(Fail<ActivateResponse>(PromoOutcome.InvalidConfiguration, 0));

            var body = new ActivateRequest
            {
                // Код передаётся ровно как ввёл пользователь: нормализация на стороне сервера
                Code = code,
                DeviceId = deviceId,
                App = _config.AppId,
                AppVersion = appVersion
            };

            // В лог — только последние 4 символа кода (требование 10)
            AppLog.Info($"Активация промокода …{MaskCode(code)} на устройство …{DeviceIdentity.Mask(deviceId)}");

            return SendWithRetryAsync<ActivateResponse>(uri, body, "activate", ct);
        }

        /// <summary>POST /api/v1/promo/status</summary>
        public Task<PromoApiResponse<StatusResponse>> CheckStatusAsync(
            string activationId, string deviceId, CancellationToken ct = default)
        {
            if (!_config.TryGetAbsoluteUri(_config.StatusPath, out var uri) || uri == null)
                return Task.FromResult(Fail<StatusResponse>(PromoOutcome.InvalidConfiguration, 0));

            var body = new StatusRequest
            {
                ActivationId = activationId,
                DeviceId = deviceId
            };

            AppLog.Info($"Проверка статуса лицензии act={LicenseStore.MaskActivationId(activationId)} " +
                        $"dev=…{DeviceIdentity.Mask(deviceId)}");

            return SendWithRetryAsync<StatusResponse>(uri, body, "status", ct);
        }

        // =====================================================================================
        //  Повторы
        // =====================================================================================

        private async Task<PromoApiResponse<T>> SendWithRetryAsync<T>(
            Uri uri, object? body, string operation, CancellationToken ct)
        {
            int maxAttempts = Math.Max(1, _config.RetryCount);
            bool conflictRetryUsed = false;
            var random = new Random();

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();

                var response = await SendOnceAsync<T>(uri, body, operation, ct).ConfigureAwait(false);

                if (response.Outcome == PromoOutcome.Success)
                    return WithAttempts(response, attempt);

                // 409 activation_conflict — ровно ОДИН тихий повтор (требование 5).
                // Второй 409 подряд уже не повторяем: IsRetryable для Conflict == false,
                // иначе «один тихий повтор» незаметно превратился бы в четыре.
                if (response.Outcome == PromoOutcome.Conflict && !conflictRetryUsed)
                {
                    conflictRetryUsed = true;
                    AppLog.Info($"{operation}: получен 409 activation_conflict — один тихий повтор.");
                    await Task.Delay(TimeSpan.FromMilliseconds(_config.RetryDelayMs), ct).ConfigureAwait(false);
                    continue;
                }

                if (!IsRetryable(response.Outcome) || attempt == maxAttempts)
                    return WithAttempts(response, attempt);

                TimeSpan delay = response.Outcome == PromoOutcome.RateLimited
                    ? ResolveRetryAfterDelay(response, random)
                    : BackoffDelay(attempt, random);

                ReportProgress($"{operation}: повтор {attempt + 1} из {maxAttempts} через {delay.TotalSeconds:0.#} с " +
                               $"(причина: {Describe(response)})");

                AppLog.Warn($"{operation}: попытка {attempt}/{maxAttempts} → {Describe(response)}. " +
                            $"Повтор через {delay.TotalMilliseconds:0} мс.");

                await Task.Delay(delay, ct).ConfigureAwait(false);
            }

            return Fail<T>(PromoOutcome.NetworkError, 0);
        }

        private static bool IsRetryable(PromoOutcome outcome) => outcome switch
        {
            PromoOutcome.NetworkError => true,
            PromoOutcome.Timeout => true,
            PromoOutcome.ServerError => true,
            PromoOutcome.RateLimited => true,
            PromoOutcome.UnparseableBody => true,
            PromoOutcome.UnexpectedResponse => true,

            // 409 повторяется ровно один раз и только в явной ветке выше
            PromoOutcome.Conflict => false,

            // 400/403/404 — окончательные ответы сервера, повторять нельзя (требование 5)
            PromoOutcome.BadRequest => false,
            PromoOutcome.Forbidden => false,
            PromoOutcome.NotFound => false,

            _ => false
        };

        /// <summary>Экспоненциальная задержка с разбросом: 800 → 1600 → 3200 мс ± 25 %.</summary>
        private TimeSpan BackoffDelay(int attempt, Random random)
        {
            double baseMs = _config.RetryDelayMs * Math.Pow(2, Math.Max(0, attempt - 1));
            double capped = Math.Min(baseMs, 30_000);
            double jitter = capped * 0.25 * (random.NextDouble() * 2 - 1);   // ±25 %

            return TimeSpan.FromMilliseconds(Math.Max(50, capped + jitter));
        }

        /// <summary>
        /// Для 429 пауза берётся ИЗ Retry-After, а не из собственной экспоненты (требования 5 и 6).
        /// </summary>
        private TimeSpan ResolveRetryAfterDelay<T>(PromoApiResponse<T> response, Random random)
        {
            double seconds = response.RetryAfterSeconds;

            if (seconds <= 0)
            {
                // Заголовок не пришёл или непонятен — откатываемся к обычной экспоненте,
                // но обязательно пишем об этом в лог: это аномалия.
                AppLog.Warn("429 без пригодного Retry-After — использую экспоненциальную задержку.");
                return BackoffDelay(1, random);
            }

            var wait = TimeSpan.FromSeconds(seconds);
            if (wait > MaxRetryAfterWait)
            {
                AppLog.Warn($"Retry-After={seconds:0} с превышает порог {MaxRetryAfterWait.TotalSeconds:0} с — " +
                            $"жду {MaxRetryAfterWait.TotalSeconds:0} с и сообщаю пользователю.");
                wait = MaxRetryAfterWait;
            }

            return wait;
        }

        // =====================================================================================
        //  Один запрос
        // =====================================================================================

        private async Task<PromoApiResponse<T>> SendOnceAsync<T>(
            Uri uri, object? body, string operation, CancellationToken ct)
        {
            try
            {
                using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, uri);

                // HTTP/1.1 без возможности апгрейда до HTTP/2
                // System.Net.HttpVersion.Version11 == new Version(1, 1).
                // (System.Net.Http.HttpVersion в этой сборке недоступен, поэтому берём
                // тип из System.Net.Primitives — он ровно про то же самое.)
                request.Version = System.Net.HttpVersion.Version11;
                request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;

                if (body != null)
                {
                    string json = JsonSerializer.Serialize(body, body.GetType(), _json);

                    var content = new StringContent(json, Encoding.UTF8);
                    // Ровно «application/json», как в контракте (без «; charset=utf-8»)
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    request.Content = content;
                }

                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                                                 .ConfigureAwait(false);

                int statusCode = (int)response.StatusCode;
                string raw = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                double retryAfter = ReadRetryAfter(response);

                AppLog.Info($"{operation}: HTTP {statusCode} ({raw.Length} байт)");

                return Classify<T>(statusCode, raw, operation, retryAfter);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;   // отмена извне — не наша проблема, пробрасываем
            }
            catch (TaskCanceledException ex)
            {
                // HttpClient.Timeout даёт TaskCanceledException (в .NET 5+ с внутренним TimeoutException)
                AppLog.Warn($"{operation}: таймаут {_config.TimeoutMs} мс ({ex.Message})");
                return Fail<T>(PromoOutcome.Timeout, 0);
            }
            catch (HttpRequestException ex)
            {
                AppLog.Warn($"{operation}: сетевая ошибка — {ex.Message}" +
                            (ex.InnerException != null ? $" ({ex.InnerException.Message})" : ""));
                return Fail<T>(PromoOutcome.NetworkError, 0);
            }
            catch (Exception ex)
            {
                // Неожиданное исключение: не повторяем, пишем подробно — это баг клиента
                AppLog.Error($"{operation}: непредвиденная ошибка", ex);
                return Fail<T>(PromoOutcome.UnexpectedResponse, 0);
            }
        }

        /// <summary>
        /// Разбирает ответ и решает, что это: наш контракт, ошибка сервера или ответ границы.
        /// </summary>
        private PromoApiResponse<T> Classify<T>(int statusCode, string raw, string operation, double retryAfterSeconds)
        {
            // 1. Пытаемся разобрать тело по нашему контракту
            T? payload = default;
            ErrorResponse? error = null;
            bool bodyParsed = false;

            try
            {
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    payload = JsonSerializer.Deserialize<T>(raw, _json);
                    error = JsonSerializer.Deserialize<ErrorResponse>(raw, _json);
                    bodyParsed = payload != null;
                }
            }
            catch (JsonException ex)
            {
                AppLog.Warn($"{operation}: тело не является валидным JSON — {ex.Message}. Начало: {Snippet(raw)}");
            }

            string? serverError = error?.Error;

            if (statusCode == 200)
            {
                if (!bodyParsed)
                {
                    // 200 с нераспарсенным телом — по ТЗ повод для повтора
                    return new PromoApiResponse<T>
                    {
                        Outcome = PromoOutcome.UnparseableBody,
                        StatusCode = statusCode,
                        ServerError = serverError
                    };
                }

                return new PromoApiResponse<T>
                {
                    Outcome = PromoOutcome.Success,
                    StatusCode = statusCode,
                    Body = payload,
                    ServerError = serverError
                };
            }

            // 2. Не-200. Ключевой момент: статус интерпретируется по контракту ТОЛЬКО если
            //    тело действительно похоже на наш ответ. Иначе это Cloudflare/прокси/WAF.
            bool looksLikeOurContract = bodyParsed && error != null && !string.IsNullOrWhiteSpace(error.Error);

            if (!looksLikeOurContract)
            {
                AppLog.Warn($"{operation}: HTTP {statusCode}, но тело не соответствует контракту — " +
                            $"возможен ответ границы (WAF/Cloudflare, например error 1010 при отсутствии User-Agent) " +
                            $"или перехват прокси. Начало тела: {Snippet(raw)}");

                return new PromoApiResponse<T>
                {
                    Outcome = PromoOutcome.UnexpectedResponse,
                    StatusCode = statusCode,
                    ServerError = serverError,
                    RetryAfterSeconds = retryAfterSeconds
                };
            }

            var outcome = statusCode switch
            {
                400 => PromoOutcome.BadRequest,
                403 => PromoOutcome.Forbidden,
                404 => PromoOutcome.NotFound,
                408 => PromoOutcome.ServerError,      // Request Timeout — повторяемо
                409 => PromoOutcome.Conflict,
                429 => PromoOutcome.RateLimited,
                >= 500 => PromoOutcome.ServerError,
                _ => PromoOutcome.UnexpectedResponse
            };

            AppLog.Info($"{operation}: сервер сообщил error=\"{serverError}\" (HTTP {statusCode})");

            return new PromoApiResponse<T>
            {
                Outcome = outcome,
                StatusCode = statusCode,
                Body = payload,
                ServerError = serverError,
                RetryAfterSeconds = retryAfterSeconds
            };
        }

        /// <summary>Возвращает Retry-After в секундах (0, если заголовка нет или он непонятен).</summary>
        private static double ReadRetryAfter(HttpResponseMessage response)
        {
            try
            {
                var retryAfter = response.Headers.RetryAfter;
                if (retryAfter == null)
                    return 0;

                double seconds = retryAfter.Delta?.TotalSeconds
                                 ?? (retryAfter.Date.HasValue
                                     ? (retryAfter.Date.Value - DateTimeOffset.UtcNow).TotalSeconds
                                     : 0);

                if (seconds < 0)
                    seconds = 0;

                if (seconds > 0)
                    AppLog.Info($"Retry-After: {seconds.ToString("0.#", CultureInfo.InvariantCulture)} с");

                return seconds;
            }
            catch (Exception ex)
            {
                AppLog.Error("Чтение заголовка Retry-After", ex);
                return 0;
            }
        }

        // =====================================================================================
        //  Мелочи
        // =====================================================================================

        private static PromoApiResponse<T> Fail<T>(PromoOutcome outcome, int statusCode) =>
            new PromoApiResponse<T> { Outcome = outcome, StatusCode = statusCode };

        private static PromoApiResponse<T> WithAttempts<T>(PromoApiResponse<T> response, int attempts) =>
            new PromoApiResponse<T>
            {
                Outcome = response.Outcome,
                StatusCode = response.StatusCode,
                Body = response.Body,
                ServerError = response.ServerError,
                RetryAfterSeconds = response.RetryAfterSeconds,
                Attempts = attempts
            };

        private void ReportProgress(string message)
        {
            try { Progress?.Invoke(message); }
            catch (Exception ex) { AppLog.Error("Подписчик Progress", ex); }
        }

        private static string Describe<T>(PromoApiResponse<T> response) =>
            response.Outcome == PromoOutcome.Success
                ? "ok"
                : $"HTTP {response.StatusCode} {response.Outcome}" +
                  (string.IsNullOrEmpty(response.ServerError) ? "" : $" error={response.ServerError}");

        /// <summary>Последние 4 символа промокода — больше в лог не попадает ничего (требование 10).</summary>
        public static string MaskCode(string? code)
        {
            if (string.IsNullOrWhiteSpace(code))
                return "----";

            string compact = code.Replace(" ", "").Replace("-", "");
            return compact.Length <= 4 ? compact : compact.Substring(compact.Length - 4);
        }

        private static string Snippet(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return "<пусто>";

            string oneLine = raw.Replace("\r", " ").Replace("\n", " ");
            return oneLine.Length <= 160 ? oneLine : oneLine.Substring(0, 160) + "…";
        }
    }
}
