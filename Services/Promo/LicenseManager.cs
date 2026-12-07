using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Yaromir_Firewall_FINAL1
{
    public enum LicenseStatus { NotActivated, Active, ActiveWithinGrace, GraceExhausted, Expired, Revoked, NotFound, ClientError }

    public sealed class LicenseRow
    {
        public string CodeSuffix { get; init; } = "----";
        public string Themes { get; init; } = "—";
        public string StateKey { get; init; } = "PromoStateNotActivated";
        public string LastVerified { get; init; } = "—";
    }

    public sealed class LicenseSnapshot
    {
        public LicenseStatus Status { get; init; } = LicenseStatus.NotActivated;
        public IReadOnlyList<int> ThemeIds { get; init; } = Array.Empty<int>();
        public IReadOnlyList<string> ServerThemeIds { get; init; } = Array.Empty<string>();
        public DateTimeOffset? ExpiresAt { get; init; }
        public DateTimeOffset? LastVerifiedUtc { get; init; }
        public string StatusLineKey { get; init; } = "PromoStateNotActivated";
        public string ActivationIdMasked { get; init; } = "—";
        public double? GraceHoursLeft { get; init; }
        public bool HasLicense { get; init; }
        public bool ThemesEnabled => ThemeIds.Count > 0;
        public IReadOnlyList<LicenseRow> Rows { get; init; } = Array.Empty<LicenseRow>();
    }

    public enum ActivationResultKind { Success, AlreadyActivated, EmptyCode, InvalidCode, InvalidCharacters, ServerUnreachable, RateLimited, Rejected, ClientError }

    public sealed class ActivationResult
    {
        public ActivationResultKind Kind { get; init; }
        public string MessageKey { get; init; } = "PromoErrGeneric";
        public double RetryAfterSeconds { get; init; }
        public string? WarningKey { get; set; }
        public static ActivationResult Of(ActivationResultKind kind, string key, double retryAfterSeconds = 0) =>
            new ActivationResult { Kind = kind, MessageKey = key, RetryAfterSeconds = retryAfterSeconds };
    }

    public sealed class LicenseManager
    {
        private static readonly Lazy<LicenseManager> LazyInstance = new Lazy<LicenseManager>(() => new LicenseManager(), LazyThreadSafetyMode.ExecutionAndPublication);
        public static LicenseManager Instance => LazyInstance.Value;

        private readonly PromoApiClient _api = PromoApiClient.Instance;
        private readonly PromoConfig _config;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private readonly object _snapshotLock = new object();
        private readonly Random _random = new Random();
        private Timer? _timer;
        private LicenseState? _state;
        private LicenseSnapshot _snapshot = new LicenseSnapshot();
        private bool _initialized;
        private bool _powerHooked;
        private int _startupCheckDone;
        private DateTimeOffset _lastAutomaticCheckUtc = DateTimeOffset.MinValue;

        public event Action? Changed;
        public string DeviceId => DeviceIdentity.Get();
        public LicenseSnapshot Snapshot { get { lock (_snapshotLock) return _snapshot; } }
        public IReadOnlyList<int> GrantedThemeIds => Snapshot.ThemeIds;

        private LicenseManager() { _config = _api.Config; }

        public static IReadOnlyList<int> GrantedThemeIdsFromDisk()
        {
            try
            {
                var state = LicenseStore.Load();
                if (state == null) return Array.Empty<int>();
                var now = DateTimeOffset.UtcNow;
                var ids = new HashSet<int>();
                foreach (var a in state.Activations)
                {
                    if (a.LastVerifiedUtc == null || (a.ExpiresAt.HasValue && a.ExpiresAt.Value <= now)) continue;
                    if (now - a.LastVerifiedUtc.Value <= TimeSpan.FromHours(PromoConfig.Shared.OfflineGraceHours))
                        foreach (var id in ThemeCatalog.MapServerThemes(a.Themes)) ids.Add(id);
                }
                return ids.ToList();
            }
            catch (Exception ex) { AppLog.Error("Чтение лицензий с диска", ex); return Array.Empty<int>(); }
        }

        public Task InitializeAsync()
        {
            if (_initialized) return Task.CompletedTask;
            _initialized = true;
            _state = LicenseStore.Load();
            RecomputeSnapshot();
            AppLog.Info($"Лицензии: app_id={_config.AppId}, app_version={SettingsManager.CurrentVersion}, device=…{DeviceIdentity.Mask(DeviceId)}");
            HookPowerEvents();
            _timer = new Timer(_ => OnPeriodicTick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            ScheduleNextPeriodicCheck();
            return Task.Run(async () =>
            {
                await FirewallService.Instance.EnsureSelfAllowRuleAsync().ConfigureAwait(false);
                if (Interlocked.CompareExchange(ref _startupCheckDone, 1, 0) == 0)
                    await RevalidateAsync("startup").ConfigureAwait(false);
            });
        }

        private void HookPowerEvents()
        {
            try { Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged; _powerHooked = true; }
            catch (Exception ex) { AppLog.Error("Подписка на события питания", ex); }
        }

        private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
        {
            if (e.Mode != Microsoft.Win32.PowerModes.Resume) return;
            _ = Task.Run(async () => { await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false); await RevalidateAsync("resume").ConfigureAwait(false); ScheduleNextPeriodicCheck(); });
        }

        private void OnPeriodicTick() => _ = Task.Run(async () => { try { await RevalidateAsync("periodic").ConfigureAwait(false); } finally { ScheduleNextPeriodicCheck(); } });

        private void ScheduleNextPeriodicCheck()
        {
            if (_timer == null) return;
            double factor = 1.0 + (_random.NextDouble() * 2 - 1) * 0.2;
            _timer.Change(TimeSpan.FromHours(Math.Max(1, _config.RevalidateIntervalHours * factor)), Timeout.InfiniteTimeSpan);
        }

        public void Shutdown()
        {
            if (_powerHooked) Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _powerHooked = false;
            _timer?.Dispose();
            _timer = null;
        }

        public async Task<ActivationResult> ActivateAsync(string? code)
        {
            if (string.IsNullOrWhiteSpace(code)) return ActivationResult.Of(ActivationResultKind.EmptyCode, "PromoErrEmptyCode");
            string raw = code.Trim().ToUpperInvariant();
            char[] separators = { '\u002D', '\u2013', '\u2014', '\u2212', ' ', '\t', '\u00A0', '\u202F', '\u200B', '\u200C', '\u200D', '\uFEFF' };
            string normalized = new string(raw.Where(c => !separators.Contains(c)).ToArray());
            if (normalized.Any(c => !((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))))
                return ActivationResult.Of(ActivationResultKind.InvalidCharacters, "PromoErrInvalidCharacters");
            if (normalized.Length < 8 || normalized.Length > 64)
                return ActivationResult.Of(ActivationResultKind.InvalidCharacters, "PromoErrInvalidLength");
            string? warningKey = normalized.Any(c => c == 'I' || c == 'O' || c == '0' || c == '1')
                ? "PromoCodeAmbiguousCharacters" : null;
            if (!await _gate.WaitAsync(0).ConfigureAwait(false)) return ActivationResult.Of(ActivationResultKind.Rejected, "PromoErrBusy");

            try
            {
                await FirewallService.Instance.EnsureSelfAllowRuleAsync().ConfigureAwait(false);
                var response = await _api.ActivateAsync(normalized, DeviceId, SettingsManager.CurrentVersion).ConfigureAwait(false);
                ActivationResult result = response.Outcome switch
                {
                    PromoOutcome.Success => HandleActivationSuccess(response.Body, normalized),
                    PromoOutcome.NotFound => ActivationResult.Of(ActivationResultKind.InvalidCode, "PromoErrInvalidCode"),
                    PromoOutcome.RateLimited => ActivationResult.Of(ActivationResultKind.RateLimited, "PromoErrRateLimited", response.RetryAfterSeconds),
                    PromoOutcome.BadRequest => ActivationResult.Of(ActivationResultKind.ClientError, "PromoErrGeneric"),
                    PromoOutcome.InvalidConfiguration => ActivationResult.Of(ActivationResultKind.ClientError, "PromoErrConfig"),
                    _ => ActivationResult.Of(ActivationResultKind.ServerUnreachable, "PromoErrServerUnreachable")
                };
                if (response.Outcome == PromoOutcome.BadRequest)
                    AppLog.Warn($"Активация: HTTP 400 error={response.ServerError}");
                if (response.Outcome != PromoOutcome.Success && response.Outcome != PromoOutcome.NotFound && response.Outcome != PromoOutcome.RateLimited && response.Outcome != PromoOutcome.BadRequest && response.Outcome != PromoOutcome.InvalidConfiguration)
                    AppLog.Warn($"Активация не выполнена: {response.Outcome}, HTTP {response.StatusCode}");
                result.WarningKey = warningKey;
                return result;
            }
            catch (Exception ex) { AppLog.Error("Активация промокода", ex); return ActivationResult.Of(ActivationResultKind.ClientError, "PromoErrGeneric"); }
            finally { _gate.Release(); }
        }

        private ActivationResult HandleActivationSuccess(ActivateResponse? body, string rawCode)
        {
            if (body == null || !body.Ok || string.IsNullOrWhiteSpace(body.ActivationId)) return ActivationResult.Of(ActivationResultKind.ClientError, "PromoErrGeneric");
            _state ??= new LicenseState { DeviceId = DeviceId };
            _state.DeviceId = DeviceId;
            var activation = _state.Activations.FirstOrDefault(a => string.Equals(a.ActivationId, body.ActivationId, StringComparison.OrdinalIgnoreCase));
            if (activation == null) { activation = new ActivationInfo { ActivationId = body.ActivationId! }; _state.Activations.Add(activation); }
            activation.CodeSuffix = PromoApiClient.MaskCode(rawCode);
            activation.Themes = LicenseStore.NormalizeThemes(body.Themes);
            activation.ExpiresAt = body.ExpiresAt;
            activation.LastVerifiedUtc = DateTimeOffset.UtcNow;
            activation.State = "active";
            LicenseStore.Save(_state);
            RecomputeSnapshot();
            AppLog.Ok($"Активация успешна (act={LicenseStore.MaskActivationId(activation.ActivationId)}, последние символы кода …{activation.CodeSuffix}, тем: {activation.Themes.Count}{(body.AlreadyActivated ? ", already_activated" : "")}).");
            return ActivationResult.Of(body.AlreadyActivated ? ActivationResultKind.AlreadyActivated : ActivationResultKind.Success, body.AlreadyActivated ? "PromoOkAlreadyActivated" : "PromoOkActivated");
        }

        public async Task<LicenseSnapshot> RevalidateAsync(string reason)
        {
            _state ??= LicenseStore.Load();
            if (_state == null || _state.Activations.Count == 0) { RecomputeSnapshot(); return Snapshot; }
            bool automatic = reason != "manual" && reason != "activate" && reason != "startup";
            if (automatic && DateTimeOffset.UtcNow - _lastAutomaticCheckUtc < TimeSpan.FromMinutes(5)) { RecomputeSnapshot(); return Snapshot; }
            if (automatic) _lastAutomaticCheckUtc = DateTimeOffset.UtcNow;
            if (!await _gate.WaitAsync(0).ConfigureAwait(false)) return Snapshot;
            try
            {
                await FirewallService.Instance.EnsureSelfAllowRuleAsync().ConfigureAwait(false);
                foreach (var activation in _state.Activations.ToList())
                {
                    var response = await _api.CheckStatusAsync(activation.ActivationId, DeviceId).ConfigureAwait(false);
                    ApplyStatusResponse(activation, response, reason);
                }
                LicenseStore.Save(_state);
            }
            catch (Exception ex) { AppLog.Error($"Проверка лицензий ({reason})", ex); }
            finally { _gate.Release(); }
            RecomputeSnapshot();
            return Snapshot;
        }

        private void ApplyStatusResponse(ActivationInfo a, PromoApiResponse<StatusResponse> response, string reason)
        {
            if (response.Outcome == PromoOutcome.Success && response.Body != null && response.Body.Ok && response.Body.Active)
            {
                a.Themes = LicenseStore.NormalizeThemes(response.Body.Themes);
                a.ExpiresAt = response.Body.ExpiresAt;
                a.LastVerifiedUtc = DateTimeOffset.UtcNow;
                a.State = "active";
                AppLog.Ok($"Статус {reason}: активация …{LicenseStore.MaskActivationId(a.ActivationId)} активна, тем: {a.Themes.Count}.");
                return;
            }
            if (response.Outcome == PromoOutcome.Forbidden)
            {
                a.State = string.Equals(response.ServerError, "expired", StringComparison.OrdinalIgnoreCase) ? "expired" : "revoked";
                AppLog.Warn($"Статус {reason}: активация …{LicenseStore.MaskActivationId(a.ActivationId)} HTTP 403 error={response.ServerError}.");
                return;
            }
            if (response.Outcome == PromoOutcome.NotFound)
            {
                a.State = "not_found";
                AppLog.Warn($"Статус {reason}: активация …{LicenseStore.MaskActivationId(a.ActivationId)} HTTP 404 not_found.");
                return;
            }
            if (response.Outcome == PromoOutcome.BadRequest || response.Outcome == PromoOutcome.InvalidConfiguration) a.State = "client_error";
            else a.State = "offline";
            AppLog.Warn($"Статус {reason}: активация …{LicenseStore.MaskActivationId(a.ActivationId)} {response.Outcome}, HTTP {response.StatusCode}; grace вычисляется по last_verified_utc.");
        }

        private void RecomputeSnapshot()
        {
            var now = DateTimeOffset.UtcNow;
            var all = _state?.Activations ?? new List<ActivationInfo>();
            var activeIds = new HashSet<int>();
            var activeServerThemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool anyOffline = false, anyGraceExhausted = false, anyExpired = false, anyRevoked = false, anyNotFound = false;
            double? graceLeft = null;
            var rows = new List<LicenseRow>();

            foreach (var a in all)
            {
                bool expired = a.ExpiresAt.HasValue && a.ExpiresAt.Value <= now;
                bool withinGrace = a.LastVerifiedUtc.HasValue && now - a.LastVerifiedUtc.Value <= TimeSpan.FromHours(_config.OfflineGraceHours);
                bool usable = !expired && (a.State == "active" || (a.State == "offline" && withinGrace));
                if (a.State == "offline") anyOffline = true;
                if (!expired && a.State == "offline" && !withinGrace) anyGraceExhausted = true;
                if (expired || a.State == "expired") anyExpired = true;
                if (a.State == "revoked") anyRevoked = true;
                if (a.State == "not_found") anyNotFound = true;
                if (usable)
                {
                    foreach (var s in LicenseStore.NormalizeThemes(a.Themes)) { activeServerThemes.Add(s); foreach (var id in ThemeCatalog.MapServerThemes(new[] { s })) activeIds.Add(id); }
                    if (a.State == "offline" && a.LastVerifiedUtc.HasValue) graceLeft = Math.Max(graceLeft ?? double.MaxValue, (TimeSpan.FromHours(_config.OfflineGraceHours) - (now - a.LastVerifiedUtc.Value)).TotalHours);
                }
                string stateKey = a.State switch { "active" => "PromoStateActive", "offline" => withinGrace ? "PromoStateActiveWithinGrace" : "PromoStateGraceExhausted", "expired" => "PromoStateExpired", "revoked" => "PromoStateRevoked", "not_found" => "PromoStateNotFound", _ => "PromoStateClientError" };
                rows.Add(new LicenseRow { CodeSuffix = a.CodeSuffix, Themes = string.Join(", ", a.Themes), StateKey = stateKey, LastVerified = a.LastVerifiedUtc.HasValue ? LicenseStore.FormatUtc(a.LastVerifiedUtc.Value) : "—" });
            }

            LicenseStatus status = all.Count == 0 ? LicenseStatus.NotActivated : activeIds.Count > 0 ? (anyOffline ? LicenseStatus.ActiveWithinGrace : LicenseStatus.Active) : anyGraceExhausted ? LicenseStatus.GraceExhausted : anyNotFound ? LicenseStatus.NotFound : anyRevoked ? LicenseStatus.Revoked : anyExpired ? LicenseStatus.Expired : LicenseStatus.ClientError;
            string key = status switch { LicenseStatus.Active => "PromoStateActive", LicenseStatus.ActiveWithinGrace => "PromoStateActiveWithinGrace", LicenseStatus.GraceExhausted => "PromoStateGraceExhausted", LicenseStatus.Expired => "PromoStateExpired", LicenseStatus.Revoked => "PromoStateRevoked", LicenseStatus.NotFound => "PromoStateNotFound", LicenseStatus.ClientError => "PromoStateClientError", _ => "PromoStateNotActivated" };
            var snapshot = new LicenseSnapshot { Status = status, ThemeIds = activeIds.ToList(), ServerThemeIds = activeServerThemes.ToList(), HasLicense = all.Count > 0, StatusLineKey = key, GraceHoursLeft = graceLeft, Rows = rows, LastVerifiedUtc = all.Where(a => a.LastVerifiedUtc.HasValue).Select(a => a.LastVerifiedUtc).Max() };
            bool changed;
            lock (_snapshotLock)
            {
                changed = !_snapshot.ThemeIds.SequenceEqual(snapshot.ThemeIds) || _snapshot.Status != snapshot.Status || _snapshot.Rows.Count != snapshot.Rows.Count;
                _snapshot = snapshot;
            }
            if (changed)
                try { Changed?.Invoke(); } catch (Exception ex) { AppLog.Error("Подписчик LicenseManager.Changed", ex); }
        }

        public void Reload() { _state = LicenseStore.Load(); RecomputeSnapshot(); }
        public async Task<(bool reachable, string messageKey)> CheckServerHealthAsync() { var r = await _api.CheckHealthAsync().ConfigureAwait(false); return (r.IsSuccess && r.Body!.Ok, r.IsSuccess && r.Body!.Ok ? "PromoHealthOk" : "PromoHealthFail"); }
    }
}
