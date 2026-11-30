using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Yaromir_Firewall_FINAL1
{
    /// <summary>Состояние лицензии так, как его видит пользователь и логика тем.</summary>
    public enum LicenseStatus
    {
        /// <summary>Код никогда не вводили (или контейнер отсутствует).</summary>
        NotActivated,

        /// <summary>Лицензия действует, проверка на сервере успешна, grace не исчерпан.</summary>
        Active,

        /// <summary>
        /// Лицензия действует по кэшу, но последняя проверка была неудачной/давней —
        /// всё ещё в пределах offline_grace_hours, темы включены.
        /// </summary>
        ActiveWithinGrace,

        /// <summary>offline_grace_hours исчерпан: темы отключены до успешной проверки.</summary>
        GraceExhausted,

        /// <summary>Срок действия истёк (expires_at в прошлом или сервер ответил expired).</summary>
        Expired,

        /// <summary>Сервер отозвал активацию (403 revoked).</summary>
        Revoked,

        /// <summary>Сервер не знает такой активации (404 not_found).</summary>
        NotFound,

        /// <summary>Запрос не удался по вине клиента/конфигурации (400, не-https base_url).</summary>
        ClientError
    }

    /// <summary>Неизменяемый снимок состояния — то, что читает UI.</summary>
    public sealed class LicenseSnapshot
    {
        public LicenseStatus Status { get; init; } = LicenseStatus.NotActivated;

        /// <summary>Темы, которые РАЗРЕШЕНО включить прямо сейчас (id приложения).</summary>
        public IReadOnlyList<int> ThemeIds { get; init; } = Array.Empty<int>();

        /// <summary>Строковые идентификаторы тем из ответа сервера (как пришли).</summary>
        public IReadOnlyList<string> ServerThemeIds { get; init; } = Array.Empty<string>();

        public DateTimeOffset? ExpiresAt { get; init; }
        public DateTimeOffset? LastVerifiedUtc { get; init; }

        /// <summary>Ключ локализации одной строки с причиной (требование 4).</summary>
        public string StatusLineKey { get; init; } = "PromoStateNotActivated";

        /// <summary>Замаскированный activation_id — только для показа/лога.</summary>
        public string ActivationIdMasked { get; init; } = "—";

        /// <summary>Осталось часов offline-grace (null, если лицензии нет).</summary>
        public double? GraceHoursLeft { get; init; }

        public bool HasLicense { get; init; }
        public bool ThemesEnabled => ThemeIds.Count > 0;
    }

    public enum ActivationResultKind
    {
        Success,
        AlreadyActivated,
        EmptyCode,
        InvalidCode,
        ServerUnreachable,
        RateLimited,
        Rejected,
        ClientError
    }

    public sealed class ActivationResult
    {
        public ActivationResultKind Kind { get; init; }

        /// <summary>Ключ локализации для пользователя. Сырые error-строки сервера не используются.</summary>
        public string MessageKey { get; init; } = "PromoErrGeneric";

        public static ActivationResult Of(ActivationResultKind kind, string messageKey) =>
            new ActivationResult { Kind = kind, MessageKey = messageKey };
    }

    /// <summary>
    /// Оркестратор промокодов: активация, плановые и внеплановые проверки статуса,
    /// offline-grace и выдача темам разрешения.
    ///
    /// Ограничения, которые соблюдены здесь явно:
    ///   • проверка статуса при запуске выполняется НЕ БОЛЕЕ одного раза (Interlocked-флаг);
    ///   • одновременно выполняется не более одного обращения к серверу (single-flight);
    ///   • между автоматическими проверками выдерживается пауза, чтобы не приближаться
    ///     к лимиту сервера 10 запросов/10 с на IP (за общим NAT могут сидеть сотни пользователей);
    ///   • promo-код не сохраняется ни здесь, ни где-либо ещё.
    /// </summary>
    public sealed class LicenseManager
    {
        private static readonly Lazy<LicenseManager> LazyInstance =
            new Lazy<LicenseManager>(() => new LicenseManager(), LazyThreadSafetyMode.ExecutionAndPublication);

        public static LicenseManager Instance => LazyInstance.Value;

        private readonly PromoApiClient _api = PromoApiClient.Instance;
        private readonly PromoConfig _config;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

        /// <summary>
        /// Защита чтения/записи _snapshot. Отдельный объект, а не _gate:
        /// _gate — асинхронный мьютекс операций (WaitAsync/Release), и использовать
        /// его ещё и как объект Monitor было бы сюрпризом для читателя кода.
        /// </summary>
        private readonly object _snapshotLock = new object();
        private readonly Random _random = new Random();

        private Timer? _timer;
        private int _startupCheckDone;                 // 0 = ещё не делали проверку при запуске
        private DateTimeOffset _lastAutomaticCheckUtc = DateTimeOffset.MinValue;
        private DateTimeOffset? _lastFailureUtc;
        private string? _lastFailureKey;
        private bool _initialized;
        private bool _powerHooked;

        /// <summary>Минимальная пауза между АВТОМАТИЧЕСКИМИ проверками.</summary>
        private static readonly TimeSpan MinAutomaticInterval = TimeSpan.FromMinutes(5);

        /// <summary>Пауза после выхода из сна: сеть поднимается не мгновенно.</summary>
        private static readonly TimeSpan ResumeDelay = TimeSpan.FromSeconds(10);

        private LicenseSnapshot _snapshot = new LicenseSnapshot();
        private LicenseState? _state;

        public event Action? Changed;

        private LicenseManager()
        {
            _config = _api.Config;
        }

        /// <summary>
        /// Темы, разрешённые лицензией, БЕЗ обращения к серверу — только по локальному контейнеру.
        /// Нужно на самом старте приложения (SettingsManager.Load), когда лицензия ещё не
        /// инициализирована, а тему уже надо выбирать.
        ///
        /// Учитывает срок действия и offline-grace: если последняя успешная проверка была
        /// дольше offline_grace_hours назад, темы не выдаются до успешной проверки (требование 4).
        /// </summary>
        public static IReadOnlyList<int> GrantedThemeIdsFromDisk()
        {
            try
            {
                var state = LicenseStore.Load();
                var activation = state?.Activation;

                if (activation == null || string.IsNullOrWhiteSpace(activation.ActivationId))
                    return Array.Empty<int>();

                var now = DateTimeOffset.UtcNow;

                if (activation.ExpiresAt.HasValue && activation.ExpiresAt.Value <= now)
                    return Array.Empty<int>();

                if (activation.LastVerifiedUtc == null)
                    return Array.Empty<int>();

                var grace = TimeSpan.FromHours(PromoConfig.Shared.OfflineGraceHours);
                if (now - activation.LastVerifiedUtc.Value > grace)
                    return Array.Empty<int>();

                return ThemeCatalog.MapServerThemes(LicenseStore.NormalizeThemes(activation.Themes));
            }
            catch (Exception ex)
            {
                AppLog.Error("Чтение лицензии с диска", ex);
                return Array.Empty<int>();
            }
        }

        public string DeviceId => DeviceIdentity.Get();

        public LicenseSnapshot Snapshot
        {
            get { lock (_snapshotLock) { return _snapshot; } }
        }

        /// <summary>Темы, разрешённые лицензией прямо сейчас (для ThemeCatalog).</summary>
        public IReadOnlyList<int> GrantedThemeIds => Snapshot.ThemeIds;

        // =================================================================================
        //  Инициализация и планировщик
        // =================================================================================

        /// <summary>
        /// Вызывать один раз из App.OnStartup (на UI-потоке — нужна подписка на PowerModeChanged).
        /// Не блокирует запуск приложения: все обращения к сети уходят в фон.
        /// </summary>
        public Task InitializeAsync()
        {
            if (_initialized)
                return Task.CompletedTask;

            _initialized = true;

            AppLog.Info($"Инициализация лицензий: device=…{DeviceIdentity.Mask(DeviceId)}, " +
                        $"grace={_config.OfflineGraceHours} ч, интервал проверки={_config.RevalidateIntervalHours} ч");

            _state = LicenseStore.Load();
            RecomputeSnapshot();

            HookPowerEvents();

            _timer = new Timer(_ => OnPeriodicTick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            ScheduleNextPeriodicCheck();

            // Проверка статуса при запуске — ровно одна (требование «не чаще одного раза за запуск»)
            return Task.Run(async () =>
            {
                try
                {
                    // Собственные запросы должны проходить через фильтры брандмауэра
                    // независимо от профиля (требование 9).
                    await FirewallService.Instance.EnsureSelfAllowRuleAsync().ConfigureAwait(false);

                    if (Interlocked.CompareExchange(ref _startupCheckDone, 1, 0) == 0)
                        await RevalidateAsync("startup").ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppLog.Error("Инициализация лицензий", ex);
                }
            });
        }

        private void HookPowerEvents()
        {
            if (_powerHooked)
                return;

            try
            {
                Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
                _powerHooked = true;
            }
            catch (Exception ex)
            {
                AppLog.Error("Подписка на события питания", ex);
            }
        }

        private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
        {
            if (e.Mode != Microsoft.Win32.PowerModes.Resume)
                return;

            AppLog.Info("Система вышла из сна — запланирована проверка лицензии.");

            // Сеть поднимается не мгновенно, поэтому проверяем с задержкой и в фоне.
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(ResumeDelay).ConfigureAwait(false);
                    await RevalidateAsync("resume").ConfigureAwait(false);
                    ScheduleNextPeriodicCheck();   // таймер во сне не тикал — пересчитываем план
                }
                catch (Exception ex)
                {
                    AppLog.Error("Проверка после выхода из сна", ex);
                }
            });
        }

        private void OnPeriodicTick()
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await RevalidateAsync("periodic").ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppLog.Error("Плановая проверка лицензии", ex);
                }
                finally
                {
                    ScheduleNextPeriodicCheck();
                }
            });
        }

        /// <summary>Следующая плановая проверка: interval ± 20 % (требование 4).</summary>
        private void ScheduleNextPeriodicCheck()
        {
            try
            {
                if (_timer == null)
                    return;

                double hours = _config.RevalidateIntervalHours;
                double jitterFactor = 1.0 + (_random.NextDouble() * 2 - 1) * 0.2;   // ±20 %
                double effectiveHours = Math.Max(0.01, hours * jitterFactor);

                var due = TimeSpan.FromHours(effectiveHours);
                _timer.Change(due, Timeout.InfiniteTimeSpan);

                AppLog.Info($"Следующая плановая проверка лицензии через {effectiveHours.ToString("0.00", CultureInfo.InvariantCulture)} ч.");
            }
            catch (Exception ex)
            {
                AppLog.Error("Планирование проверки лицензии", ex);
            }
        }

        /// <summary>Освобождение ресурсов при выходе (App.OnExit).</summary>
        public void Shutdown()
        {
            try
            {
                if (_powerHooked)
                {
                    // SystemEvents — статическое событие: без отписки окно не будет собрано сборщиком мусора
                    Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                    _powerHooked = false;
                }

                _timer?.Dispose();
                _timer = null;
            }
            catch (Exception ex)
            {
                AppLog.Error("Остановка LicenseManager", ex);
            }
        }

        // =================================================================================
        //  Активация
        // =================================================================================

        public async Task<ActivationResult> ActivateAsync(string? code)
        {
            if (string.IsNullOrWhiteSpace(code))
                return ActivationResult.Of(ActivationResultKind.EmptyCode, "PromoErrEmptyCode");

            string raw = code.Trim();

            if (!await _gate.WaitAsync(0).ConfigureAwait(false))
                return ActivationResult.Of(ActivationResultKind.Rejected, "PromoErrBusy");

            try
            {
                // Требование 9: активация обязана работать и до, и после применения строгих профилей.
                await FirewallService.Instance.EnsureSelfAllowRuleAsync().ConfigureAwait(false);

                var response = await _api.ActivateAsync(raw, DeviceId, SettingsManager.CurrentVersion)
                                         .ConfigureAwait(false);

                switch (response.Outcome)
                {
                    case PromoOutcome.Success:
                        return HandleActivationSuccess(response.Body);

                    case PromoOutcome.NotFound:
                        // Нейтральный текст: сервер намеренно не различает
                        // «неверный / использован / отозван / просрочен».
                        AppLog.Warn($"Активация …{PromoApiClient.MaskCode(raw)}: сервер ответил " +
                                    $"{response.StatusCode} error={response.ServerError}");
                        return ActivationResult.Of(ActivationResultKind.InvalidCode, "PromoErrInvalidCode");

                    case PromoOutcome.RateLimited:
                        AppLog.Warn("Активация: сервер ограничил частоту запросов (429).");
                        return ActivationResult.Of(ActivationResultKind.RateLimited, "PromoErrRateLimited");

                    case PromoOutcome.Forbidden:
                        // Для /activate контракт не описывает 403 — не выдумываем смысл,
                        // но и за «код не найден» это не выдаём.
                        AppLog.Warn($"Активация: сервер отклонил запрос ({response.StatusCode}, error={response.ServerError}).");
                        return ActivationResult.Of(ActivationResultKind.Rejected, "PromoErrRejected");

                    case PromoOutcome.BadRequest:
                        // 400 = баг клиента. Пользователю техническую подробность не показываем.
                        AppLog.Warn($"Активация: сервер считает запрос некорректным (400, error={response.ServerError}). " +
                                    $"Это ошибка клиента, нужна правка.");
                        return ActivationResult.Of(ActivationResultKind.ClientError, "PromoErrGeneric");

                    case PromoOutcome.InvalidConfiguration:
                        return ActivationResult.Of(ActivationResultKind.ClientError, "PromoErrConfig");

                    default:
                        // NetworkError / Timeout / ServerError / UnexpectedResponse / UnparseableBody —
                        // все повторы уже исчерпаны. Лицензию НЕ трогаем.
                        AppLog.Warn($"Активация не выполнена после {response.Attempts} попыток: {response.Outcome} " +
                                    $"(HTTP {response.StatusCode}).");
                        return ActivationResult.Of(ActivationResultKind.ServerUnreachable, "PromoErrServerUnreachable");
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("Активация промокода", ex);
                return ActivationResult.Of(ActivationResultKind.ClientError, "PromoErrGeneric");
            }
            finally
            {
                _gate.Release();
            }
        }

        private ActivationResult HandleActivationSuccess(ActivateResponse? body)
        {
            if (body == null || !body.Ok || string.IsNullOrWhiteSpace(body.ActivationId))
            {
                AppLog.Warn("Сервер вернул 200, но тело не содержит признака успешной активации — игнорируем.");
                return ActivationResult.Of(ActivationResultKind.ClientError, "PromoErrGeneric");
            }

            var activation = new ActivationInfo
            {
                ActivationId = body.ActivationId!,
                Themes = LicenseStore.NormalizeThemes(body.Themes),
                ExpiresAt = body.ExpiresAt,
                LastVerifiedUtc = DateTimeOffset.UtcNow
            };

            // Промокод намеренно НЕ сохраняется: дальше роль доказательства играет activation_id.
            _state = new LicenseState
            {
                DeviceId = DeviceId,
                Activation = activation
            };

            if (!LicenseStore.Save(_state))
            {
                AppLog.Warn("Активация принята сервером, но локально сохранить лицензию не удалось.");
                return ActivationResult.Of(ActivationResultKind.ClientError, "PromoErrSaveFailed");
            }

            _lastFailureUtc = null;
            _lastFailureKey = null;
            _forcedStatus = null;
            _startupCheckDone = 1;      // активация сама по себе подтвердила лицензию — повторная проверка не нужна

            RecomputeSnapshot();

            AppLog.Ok($"Активация успешна (act={LicenseStore.MaskActivationId(activation.ActivationId)}, " +
                      $"тем: {activation.Themes.Count}" +
                      (body.AlreadyActivated ? ", повторная активация — already_activated" : "") + ").");

            return body.AlreadyActivated
                ? ActivationResult.Of(ActivationResultKind.AlreadyActivated, "PromoOkAlreadyActivated")
                : ActivationResult.Of(ActivationResultKind.Success, "PromoOkActivated");
        }

        // =================================================================================
        //  Проверка статуса
        // =================================================================================

        /// <summary>
        /// Проверяет лицензию на сервере. Single-flight: если проверка уже идёт,
        /// повторный вызов просто возвращает текущий снимок.
        /// </summary>
        public async Task<LicenseSnapshot> RevalidateAsync(string reason)
        {
            if (_state?.Activation == null)
            {
                RecomputeSnapshot();
                return Snapshot;
            }

            bool automatic = reason != "manual" && reason != "activate";

            if (automatic)
            {
                // Не стучим чаще необходимого: лимит сервера общий на IP за NAT.
                if (DateTimeOffset.UtcNow - _lastAutomaticCheckUtc < MinAutomaticInterval)
                {
                    AppLog.Info($"Проверка лицензии ({reason}) пропущена: с предыдущей прошло меньше " +
                                $"{MinAutomaticInterval.TotalMinutes:0} мин.");
                    RecomputeSnapshot();   // grace мог истечь и без сервера
                    return Snapshot;
                }

                _lastAutomaticCheckUtc = DateTimeOffset.UtcNow;
            }

            if (!await _gate.WaitAsync(0).ConfigureAwait(false))
            {
                AppLog.Info($"Проверка лицензии ({reason}) пропущена: другая операция уже выполняется.");
                return Snapshot;
            }

            try
            {
                await FirewallService.Instance.EnsureSelfAllowRuleAsync().ConfigureAwait(false);

                var response = await _api.CheckStatusAsync(_state.Activation.ActivationId, DeviceId)
                                         .ConfigureAwait(false);

                ApplyStatusResponse(response, reason);
            }
            catch (Exception ex)
            {
                AppLog.Error($"Проверка лицензии ({reason})", ex);
                _lastFailureUtc = DateTimeOffset.UtcNow;
                _lastFailureKey = "PromoStateCheckFailed";
            }
            finally
            {
                _gate.Release();
            }

            RecomputeSnapshot();
            return Snapshot;
        }

        private void ApplyStatusResponse(PromoApiResponse<StatusResponse> response, string reason)
        {
            var activation = _state?.Activation;

            switch (response.Outcome)
            {
                case PromoOutcome.Success:
                {
                    var body = response.Body!;

                    if (!body.Ok || !body.Active)
                    {
                        // 200, но «не активна» — сервер считает лицензию недействующей.
                        AppLog.Warn($"Статус ({reason}): сервер ответил ok/active=false, error={response.ServerError}. Темы отключены.");
                        _lastFailureUtc = null;
                        _lastFailureKey = null;
                        Invalidate(activation, LicenseStatus.Revoked);
                        return;
                    }

                    activation!.Themes = LicenseStore.NormalizeThemes(body.Themes);
                    activation.ExpiresAt = body.ExpiresAt;
                    activation.LastVerifiedUtc = DateTimeOffset.UtcNow;

                    _lastFailureUtc = null;
                    _lastFailureKey = null;
                    _forcedStatus = null;   // сервер подтвердил активность — прежний вердикт снят
                    LicenseStore.Save(_state!);

                    AppLog.Ok($"Статус ({reason}): лицензия активна, тем: {activation.Themes.Count}.");
                    return;
                }

                case PromoOutcome.Forbidden:
                {
                    string? error = response.ServerError;

                    if (string.Equals(error, "expired", StringComparison.OrdinalIgnoreCase))
                    {
                        AppLog.Warn($"Статус ({reason}): срок действия лицензии истёк. Темы отключены.");
                        _lastFailureKey = "PromoStateExpired";
                        _lastFailureUtc = DateTimeOffset.UtcNow;
                        // Контейнер сохраняем: пользователь должен видеть причину, а не «не активировано»
                        MarkStatus(LicenseStatus.Expired);
                    }
                    else
                    {
                        // revoked и любой другой 403 трактуем как отзыв
                        AppLog.Warn($"Статус ({reason}): сервер отозвал лицензию (error={error}). Темы отключены.");
                        _lastFailureKey = "PromoStateRevoked";
                        _lastFailureUtc = DateTimeOffset.UtcNow;
                        Invalidate(activation, LicenseStatus.Revoked);
                    }

                    return;
                }

                case PromoOutcome.NotFound:
                    AppLog.Warn($"Статус ({reason}): сервер не знает такую активацию (not_found). Темы отключены.");
                    _lastFailureKey = "PromoStateNotFound";
                    _lastFailureUtc = DateTimeOffset.UtcNow;
                    Invalidate(activation, LicenseStatus.NotFound);
                    return;

                case PromoOutcome.BadRequest:
                    AppLog.Warn($"Статус ({reason}): сервер отклонил запрос как некорректный (400, " +
                                $"error={response.ServerError}). Это ошибка клиента.");
                    _lastFailureUtc = DateTimeOffset.UtcNow;
                    _lastFailureKey = "PromoStateClientError";
                    return;

                case PromoOutcome.InvalidConfiguration:
                    _lastFailureUtc = DateTimeOffset.UtcNow;
                    _lastFailureKey = "PromoStateConfigError";
                    return;

                default:
                    // Сеть/таймаут/5xx/429/странный ответ границы — лицензию НЕ трогаем,
                    // работает offline-grace по last_verified_utc.
                    _lastFailureUtc = DateTimeOffset.UtcNow;
                    _lastFailureKey = response.Outcome == PromoOutcome.RateLimited
                        ? "PromoStateRateLimited"
                        : "PromoStateUnreachable";

                    AppLog.Warn($"Статус ({reason}): проверка не удалась ({response.Outcome}, HTTP {response.StatusCode}, " +
                                $"попыток: {response.Attempts}). Работаем по кэшу в пределах grace.");
                    return;
            }
        }

        /// <summary>Сервер сказал, что активация мертва: удаляем контейнер.</summary>
        private void Invalidate(ActivationInfo? activation, LicenseStatus status)
        {
            LicenseStore.Clear();

            if (_state != null)
                _state.Activation = null;

            _forcedStatus = status;
        }

        /// <summary>
        /// Статус, который сервер сообщил последним (expired/revoked/not_found).
        /// Имеет приоритет над вычислением по grace, пока пользователь не введёт новый код.
        /// </summary>
        private LicenseStatus? _forcedStatus;

        private void MarkStatus(LicenseStatus status)
        {
            _forcedStatus = status;
        }

        // =================================================================================
        //  Снимок состояния
        // =================================================================================

        private void RecomputeSnapshot()
        {
            var now = DateTimeOffset.UtcNow;
            var activation = _state?.Activation;

            LicenseSnapshot snapshot;

            if (activation == null || string.IsNullOrWhiteSpace(activation.ActivationId))
            {
                snapshot = new LicenseSnapshot
                {
                    Status = _forcedStatus ?? LicenseStatus.NotActivated,
                    ThemeIds = Array.Empty<int>(),
                    ServerThemeIds = Array.Empty<string>(),
                    HasLicense = false,
                    ActivationIdMasked = "—",
                    StatusLineKey = _forcedStatus switch
                    {
                        LicenseStatus.Revoked => "PromoStateRevoked",
                        LicenseStatus.Expired => "PromoStateExpired",
                        LicenseStatus.NotFound => "PromoStateNotFound",
                        _ => "PromoStateNotActivated"
                    }
                };
            }
            else
            {
                var serverThemes = LicenseStore.NormalizeThemes(activation.Themes);
                var themeIds = ThemeCatalog.MapServerThemes(serverThemes);

                double? graceLeft = null;
                LicenseStatus status;
                string statusKey;

                // 1. Срок действия
                if (activation.ExpiresAt.HasValue && activation.ExpiresAt.Value <= now)
                {
                    status = LicenseStatus.Expired;
                    statusKey = "PromoStateExpired";
                    themeIds = new List<int>();
                }
                // 2. Последняя успешная проверка и offline-grace
                else if (activation.LastVerifiedUtc == null)
                {
                    status = LicenseStatus.GraceExhausted;
                    statusKey = "PromoStateGraceExhausted";
                    themeIds = new List<int>();
                }
                else
                {
                    var age = now - activation.LastVerifiedUtc.Value;
                    var grace = TimeSpan.FromHours(_config.OfflineGraceHours);
                    graceLeft = Math.Max(0, (grace - age).TotalHours);

                    if (age > grace)
                    {
                        status = LicenseStatus.GraceExhausted;
                        statusKey = "PromoStateGraceExhausted";
                        themeIds = new List<int>();
                    }
                    else if (_lastFailureUtc != null)
                    {
                        status = LicenseStatus.ActiveWithinGrace;
                        statusKey = _lastFailureKey ?? "PromoStateActiveWithinGrace";
                    }
                    else
                    {
                        status = LicenseStatus.Active;
                        statusKey = "PromoStateActive";
                    }
                }

                // Явный вердикт сервера (отзыв/истечение) важнее локальных расчётов
                if (_forcedStatus == LicenseStatus.Revoked ||
                    _forcedStatus == LicenseStatus.NotFound ||
                    _forcedStatus == LicenseStatus.Expired)
                {
                    status = _forcedStatus.Value;
                    statusKey = status switch
                    {
                        LicenseStatus.Revoked => "PromoStateRevoked",
                        LicenseStatus.NotFound => "PromoStateNotFound",
                        _ => "PromoStateExpired"
                    };
                    themeIds = new List<int>();
                }

                snapshot = new LicenseSnapshot
                {
                    Status = status,
                    ThemeIds = themeIds,
                    ServerThemeIds = serverThemes,
                    ExpiresAt = activation.ExpiresAt,
                    LastVerifiedUtc = activation.LastVerifiedUtc,
                    HasLicense = true,
                    ActivationIdMasked = LicenseStore.MaskActivationId(activation.ActivationId),
                    GraceHoursLeft = graceLeft,
                    StatusLineKey = statusKey
                };
            }

            bool themesChanged;

            lock (_snapshotLock)
            {
                themesChanged = !_snapshot.ThemeIds.SequenceEqual(snapshot.ThemeIds)
                                || _snapshot.Status != snapshot.Status;

                _snapshot = snapshot;
            }

            if (themesChanged)
            {
                AppLog.Info($"Состояние лицензии: {snapshot.Status}, доступно тем по лицензии: {snapshot.ThemeIds.Count} " +
                            $"({string.Join(", ", snapshot.ThemeIds)}).");

                try { Changed?.Invoke(); }
                catch (Exception ex) { AppLog.Error("Подписчик LicenseManager.Changed", ex); }
            }
        }

        /// <summary>Перечитать лицензию с диска (например, после ручного вмешательства).</summary>
        public void Reload()
        {
            _state = LicenseStore.Load();
            _forcedStatus = null;
            _lastFailureUtc = null;
            _lastFailureKey = null;
            RecomputeSnapshot();
        }

        /// <summary>Диагностика: доступен ли сервер. Используется кнопкой «Проверить соединение».</summary>
        public async Task<(bool reachable, string messageKey)> CheckServerHealthAsync()
        {
            try
            {
                var response = await _api.CheckHealthAsync().ConfigureAwait(false);

                if (response.IsSuccess && response.Body!.Ok)
                    return (true, "PromoHealthOk");

                AppLog.Warn($"Диагностика сервера: {response.Outcome}, HTTP {response.StatusCode}.");
                return (false, "PromoHealthFail");
            }
            catch (Exception ex)
            {
                AppLog.Error("Диагностика сервера", ex);
                return (false, "PromoHealthFail");
            }
        }
    }
}
