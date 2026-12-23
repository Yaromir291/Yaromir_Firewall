using System;
using System.Diagnostics;
using System.Threading;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Yaromir_Firewall_FINAL1
{
    public class FirewallService
    {
        private static FirewallService? _instance = null;
        public static FirewallService Instance => _instance ??= new FirewallService();

        // Путь к логу теперь живёт в AppLog (единая точка записи и ротации).

        // ==================== Имена правил ====================
        // Префикс YFW_ у служебных правил, чтобы их нельзя было спутать
        // с правилами программ (Block_<имя>) и с правилами других приложений.
        private const string RuleLocalSubnet = "YFW_Allow_LocalSubnet";
        private const string RuleBlockInternetV4 = "YFW_Block_Internet_v4";
        private const string RuleBlockInternetV6 = "YFW_Block_Internet_v6";

        /// <summary>
        /// УСТАРЕВШЕЕ правило «разрешить исходящий трафик самого приложения».
        /// Его создавали старые версии ради проверки лицензий и активации промокодов; сервер
        /// и промокоды удалены, правило больше не создаётся. Но у тех, кто обновился со старой
        /// версии, оно осталось в Windows Firewall навсегда (Stop() его не снимал), поэтому
        /// имя хранится здесь ТОЛЬКО для очистки (см. LegacyRules).
        /// </summary>
        private const string LegacyRuleAllowSelfOut = "YFW_Allow_Self_Out";

        /// <summary>Полный путь к собственному .exe (для правил и для защиты от само-блокировки).</summary>
        public static string OwnExecutablePath { get; } = ResolveOwnPath();

        /// <summary>Имя собственного .exe, например "Yaromir_Firewall_FINAL1.exe".</summary>
        public static string OwnExecutableName { get; } =
            string.IsNullOrEmpty(OwnExecutablePath) ? "" : Path.GetFileName(OwnExecutablePath);

        private static string ResolveOwnPath()
        {
            try
            {
                using var self = Process.GetCurrentProcess();
                return self.MainModule?.FileName ?? "";
            }
            catch (Exception ex)
            {
                AppLog.Error("Определение собственного пути .exe", ex);
                return "";
            }
        }

        /// <summary>
        /// Та ли это программа, что и мы сами. Нужно в двух местах:
        /// NetworkMonitor не должен спрашивать пользователя о наших же запросах,
        /// а BlockProgram — блокировать сам себя.
        /// </summary>
        public static bool IsOwnExecutable(string? exeName)
        {
            if (string.IsNullOrWhiteSpace(exeName))
                return false;

            string name = Path.GetFileName(exeName.Trim());

            if (!string.IsNullOrEmpty(OwnExecutableName) &&
                string.Equals(name, OwnExecutableName, StringComparison.OrdinalIgnoreCase))
                return true;

            // Имя процесса без расширения — на случай, если .exe переименован при установке
            try
            {
                using var self = Process.GetCurrentProcess();
                return string.Equals(Path.GetFileNameWithoutExtension(name), self.ProcessName,
                                     StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        // Правила старых версий — удаляются при первом запуске новой версии (миграция).
        private static readonly string[] LegacyRules =
        {
            "Block_All_Inbound",
            "Allow_LocalSubnet_Inbound",
            LegacyRuleAllowSelfOut
        };

        /// <summary>Служебные правила базовой защиты (пересоздаются при каждом запуске).</summary>
        private static readonly string[] ServiceRules =
        {
            RuleLocalSubnet,
            RuleBlockInternetV4,
            RuleBlockInternetV6
        };

        /// <summary>Правило для netsh: имя (для реестра), команда и пометка для лога.</summary>
        private sealed record RuleAdd(string Name, string Command, string Kind);

        // ==================== «Всё, кроме локальной сети» ====================
        // ⚠️ ВАЖНО. В Windows Firewall правило BLOCK ВСЕГДА приоритетнее ALLOW,
        // порядок не важен. Поэтому старая связка
        //     Block_All_Inbound (block, protocol=any)  +  Allow_LocalSubnet_Inbound (allow)
        // не работала: локальная сеть блокировалась вместе со всем остальным,
        // а allow-правило было мёртвым.
        //
        // Правильный способ без своего драйвера — блокировать НЕ «всё»,
        // а только диапазоны публичных адресов. Тогда под правило не попадают
        // 10/8, 172.16/12, 192.168/16, 169.254/16, 127/8 — локальная сеть живёт.
        //
        // БЫЛО: диапазоны специально обходили 100.64.0.0/10 (CGNAT операторов, RFC 6598)
        // и обрывались на 223.255.255.255 — то есть мультикаст 224/4, зарезервированный 240/4
        // и 255.255.255.255 оставались «дырой». Теперь они внутри блокируемых диапазонов.
        //
        // ВАЖНО про смысл: правило входящее, а remoteip — это ИСТОЧНИК пакета. Так блокируются
        // пакеты, ПРИШЕДШИЕ С адресов CGNAT/мультикаста/широковещания (подмена источника,
        // «мартышки», трафик из пространства оператора). Приходящий к нам мультикаст-ТРАФИК
        // (mDNS, SSDP) отсекается по АДРЕСУ НАЗНАЧЕНИЯ (localip) — это отдельное решение,
        // оно ломает обнаружение устройств в локальной сети и здесь намеренно не применяется.
        // Широковещание 255.255.255.255 по localip тем более не режем: так приходят ответы DHCP.
        private const string PublicIpv4Ranges =
            "1.0.0.0-9.255.255.255," +
            "11.0.0.0-126.255.255.255," +          // включая CGNAT 100.64.0.0/10
            "128.0.0.0-169.253.255.255," +
            "169.255.0.0-172.15.255.255," +
            "172.32.0.0-192.167.255.255," +
            "192.169.0.0-255.255.255.255";         // включая 224.0.0.0/4, 240.0.0.0/4 и 255.255.255.255

        // Глобальный unicast IPv6 (2000::/3). Не трогаем ::1, fe80::/10 (link-local), fc00::/7 (ULA).
        private const string PublicIpv6Ranges =
            "2000::-3fff:ffff:ffff:ffff:ffff:ffff:ffff";

        // Правила, которые мы реально создали. Источник правды для счётчика в UI —
        // больше не нужно каждые 5 секунд дёргать `netsh show rule name=all`.
        // ConcurrentDictionary: пишут фоновые потоки, читает UI-поток.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _appliedRules =
            new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        // Кэш «имя процесса -> полный путь». Поиск пути — самая дорогая операция,
        // повторять её для одной и той же программы нет смысла.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _pathCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private bool _started;

        public FirewallService()
        {
            // Каждое обращение к netsh теперь логируется само: успех, код возврата и текст ошибки.
            NetshRunner.Completed += OnNetshCompleted;
        }

        private void OnNetshCompleted(NetshResult result)
        {
            string label = string.IsNullOrEmpty(result.Label) ? "без метки" : result.Label;

            if (result.Success)
            {
                Log($"[+] netsh OK «{label}» ({result.Commands.Count} команд): {string.Join(" | ", result.Commands)}");
            }
            else if (result.Tolerated)
            {
                // Ожидаемый отказ: например delete правила, которого и так не было.
                Log($"[i] netsh «{label}»: {result.FailText} — ожидаемо, игнорируем.");
            }
            else
            {
                Log($"[!] netsh ОТКАЗ «{label}» (код {result.ExitCode}): {result.FailText} | " +
                    $"Команды: {string.Join(" | ", result.Commands)}");
            }
        }

        /// <summary>
        /// Пишет в общий лог приложения (Services/AppLog.cs).
        /// Свой File.AppendAllText убран: он не был защищён от параллельной записи,
        /// и при одновременном обращении из UI-потока и таймера строки могли теряться.
        /// </summary>
        private void Log(string message) => AppLog.Write(message);

        /// <summary>
        /// Включает базовую защиту. UI-поток не блокирует: вся работа с netsh уходит в пул потоков.
        /// </summary>
        /// <param name="runMigration">
        /// true — первый запуск или смена версии: дополнительно вычищаем правила старых версий.
        /// При обычном перезапуске той же версии это лишние вызовы netsh. Сами служебные правила
        /// пересоздаются при КАЖДОМ запуске: Stop() снимает их при выходе, так что без этого
        /// защиты после перезапуска просто не было бы.
        /// </param>
        public void Start(bool runMigration = true)
        {
            if (_started) return;
            _started = true;

            _ = Task.Run(() =>
            {
                try
                {
                    ApplyBaseProtection(runMigration);
                }
                catch (Exception ex)
                {
                    Log($"[!] Ошибка блокировки: {ex.Message}");
                }

                ApplyBlacklistCore();

                // Принудительная сверка с реальным состоянием Windows Firewall: что программа
                // «применила» и что система реально приняла — разные вещи.
                try { ResyncRuleCache(); }
                catch (Exception ex) { Log($"[!] Сверка правил не удалась: {ex.Message}"); }

                StartResyncTimer();
            });
        }

        private void ApplyBaseProtection(bool runMigration)
        {
            // Шаг 1. Очистка. Здесь отказ — норма (правила могло и не быть), поэтому tolerateFailure.
            // РАНЬШЕ delete и add шли ОДНИМ пакетом с tolerateFailure: первый же delete
            // несуществующего правила (код 1) превращал весь отчёт в «ожидаемо, игнорируем» —
            // успешное создание allow-правила не попадало в лог, а провал add не был виден.
            var cleanup = new List<string>();

            if (runMigration)
            {
                Log("[i] Первый запуск этой версии — удаляем правила старых версий.");
                foreach (var legacy in LegacyRules)
                    cleanup.Add($"advfirewall firewall delete rule name=\"{legacy}\"");
            }

            foreach (var name in ServiceRules)
                cleanup.Add($"advfirewall firewall delete rule name=\"{name}\"");

            NetshRunner.Run(cleanup, "очистка служебных правил", tolerateFailure: true);

            // Шаг 2. Создание — СТРОГО, отдельным пакетом. Итог по каждому правилу — в лог.
            var adds = new List<RuleAdd>
            {
                new RuleAdd(RuleLocalSubnet,
                    $"advfirewall firewall add rule name=\"{RuleLocalSubnet}\" dir=in action=allow remoteip=localsubnet",
                    "allow, локальная сеть"),
                new RuleAdd(RuleBlockInternetV4,
                    $"advfirewall firewall add rule name=\"{RuleBlockInternetV4}\" dir=in action=block protocol=any remoteip={PublicIpv4Ranges}",
                    "block, публичный IPv4"),
                new RuleAdd(RuleBlockInternetV6,
                    $"advfirewall firewall add rule name=\"{RuleBlockInternetV6}\" dir=in action=block protocol=any remoteip={PublicIpv6Ranges}",
                    "block, публичный IPv6")
            };

            ApplyRules(adds, "базовая защита");

            int ok = adds.Count(a => _appliedRules.ContainsKey(a.Name));
            if (ok == adds.Count)
                Log("[+] Базовая защита включена: входящие из интернета заблокированы, локальная сеть разрешена.");
            else
                Log($"[!] Базовая защита включена НЕ полностью: система приняла {ok} из {adds.Count} правил.");
        }

        /// <summary>
        /// Применяет правила строгим пакетом и отмечает в реестре ТОЛЬКО те, чью команду
        /// netsh выполнил с кодом 0. Раньше реестр заполнялся заранее и независимо от результата,
        /// поэтому счётчик в интерфейсе и IsBlocked «врали» при любом отказе системы.
        /// </summary>
        private NetshResult ApplyRules(IReadOnlyList<RuleAdd> adds, string label)
        {
            var result = NetshRunner.Run(adds.Select(a => a.Command).ToList(), label);
            RecordApplied(adds, result);
            return result;
        }

        private async Task<NetshResult> ApplyRulesAsync(IReadOnlyList<RuleAdd> adds, string label)
        {
            var result = await NetshRunner.RunAsync(adds.Select(a => a.Command).ToList(), label).ConfigureAwait(false);
            RecordApplied(adds, result);
            return result;
        }

        private void RecordApplied(IReadOnlyList<RuleAdd> adds, NetshResult result)
        {
            foreach (var add in adds)
            {
                var item = result.Items.FirstOrDefault(i => i.Command == add.Command);

                if (item != null && item.Success)
                {
                    _appliedRules[add.Name] = 0;
                    Log($"[+] Правило «{add.Name}» ({add.Kind}) принято системой.");
                }
                else
                {
                    _appliedRules.TryRemove(add.Name, out _);
                    string why = item != null ? item.FailText : result.FailText;
                    Log($"[!] Правило «{add.Name}» ({add.Kind}) НЕ применено: {why}");
                }
            }
        }

        /// <summary>
        /// Снимает защиту. Вызывается из App.OnExit — здесь синхронно и быстро,
        /// иначе процесс завершится раньше, чем правила удалятся.
        /// </summary>
        public void Stop()
        {
            _started = false;
            StopResyncTimer();

            try
            {
                var commands = new List<string>
                {
                    $"advfirewall firewall delete rule name=\"{RuleBlockInternetV4}\"",
                    $"advfirewall firewall delete rule name=\"{RuleBlockInternetV6}\"",
                    $"advfirewall firewall delete rule name=\"{RuleLocalSubnet}\""
                };

                foreach (var legacy in LegacyRules)
                    commands.Add($"advfirewall firewall delete rule name=\"{legacy}\"");

                NetshRunner.Run(commands, "снятие базовой защиты", tolerateFailure: true);

                _appliedRules.TryRemove(RuleBlockInternetV4, out _);
                _appliedRules.TryRemove(RuleBlockInternetV6, out _);
                _appliedRules.TryRemove(RuleLocalSubnet, out _);

                Log("[+] Базовая защита отключена.");
            }
            catch (Exception ex)
            {
                Log($"[!] Ошибка отключения защиты: {ex.Message}");
            }
        }

        /// <summary>Публичная обёртка: не блокирует вызывающий (UI) поток.</summary>
        public void ApplyBlacklist() => _ = Task.Run((Action)ApplyBlacklistCore);

        /// <summary>
        /// Пересоздаёт правила чёрного списка ОДНИМ пакетом netsh.
        /// Раньше: 1 процесс на каждое удаление + 2 процесса на каждую программу
        /// (20 программ в списке = 40+ процессов netsh = секунды ожидания).
        /// Теперь: 1 процесс на всё.
        /// </summary>
        private void ApplyBlacklistCore()
        {
            try
            {
                var settings = SettingsManager.Instance;
                // 1. Сносим все правила программ, созданные нами ранее.
                //    Отдельным пакетом и с tolerateFailure: delete несуществующего правила
                //    возвращает код 1, и это НЕ ошибка — иначе строгий пакет ниже
                //    считал бы всю операцию проваленной.
                var deleteCommands = GetBlockRuleNames()
                    .Select(ruleName => $"advfirewall firewall delete rule name=\"{ruleName}\"")
                    .ToList();

                if (deleteCommands.Count > 0)
                    NetshRunner.Run(deleteCommands, "очистка старых правил программ", tolerateFailure: true);

                foreach (var key in _appliedRules.Keys.Where(k => k.StartsWith("Block_", StringComparison.OrdinalIgnoreCase)).ToList())
                    _appliedRules.TryRemove(key, out _);

                // 2. Сначала резолвим ВСЕ пути (это дорогая операция), потом один раз дёргаем netsh
                var adds = new List<RuleAdd>();

                foreach (var exeName in settings.BlackListCopy())
                {
                    string fullPath = FindProcessPath(exeName);
                    if (string.IsNullOrEmpty(fullPath))
                    {
                        Log($"[!] Не удалось найти путь к {exeName} — правило не создано. " +
                            $"Программа будет заблокирована только после того, как её запустят и добавят заново.");
                        continue;
                    }

                    string ruleName = RuleNameFor(exeName);
                    adds.Add(new RuleAdd(ruleName,
                        $"advfirewall firewall add rule name=\"{ruleName}\" dir=in action=block program=\"{fullPath}\"",
                        $"блокировка {exeName}, входящие"));
                    adds.Add(new RuleAdd(ruleName + "_out",
                        $"advfirewall firewall add rule name=\"{ruleName}_out\" dir=out action=block program=\"{fullPath}\"",
                        $"блокировка {exeName}, исходящие"));
                }

                if (adds.Count == 0)
                {
                    Log("[i] Чёрный список пуст — правила программ не создавались.");
                    return;
                }

                // Строгая проверка: реестр заполняется по каждому правилу отдельно.
                ApplyRules(adds, "чёрный список");

                int applied = adds.Count(a => _appliedRules.ContainsKey(a.Name));
                if (applied == adds.Count)
                    Log($"[+] Чёрный список применён: {adds.Count / 2} программ, {adds.Count} правил.");
                else
                    Log($"[!] Чёрный список применён НЕ полностью: система приняла {applied} из {adds.Count} правил.");
            }
            catch (Exception ex)
            {
                Log($"[!] Ошибка применения чёрного списка: {ex.Message}");
            }
        }

        /// <summary>Имя inbound-правила блокировки для программы.</summary>
        private static string RuleNameFor(string exeName) =>
            $"Block_{Path.GetFileNameWithoutExtension(exeName)}";

        /// <summary>
        /// Блокирует программу, НЕ блокируя вызывающий поток.
        /// Раньше этот метод вызывался из обработчика кнопки и мог держать UI мёртвым
        /// десятки секунд (поиск пути + несколько процессов netsh подряд).
        /// Если нужен результат и показ ошибки пользователю — зови BlockProgramAsync.
        /// </summary>
        public void BlockProgram(string exeName, bool killRunning)
            => _ = Task.Run(() => BlockProgramAsync(exeName, killRunning));

        /// <summary>
        /// Асинхронная версия: возвращает результат, чтобы UI мог честно сказать
        /// «заблокировано» или «не получилось, вот причина».
        /// </summary>
        public async Task<NetshResult> BlockProgramAsync(string exeName, bool killRunning)
        {
            // Нельзя заблокировать самих себя: приложение перестанет проверять обновления
            // и управлять правилами. В Windows Firewall block всегда приоритетнее allow,
            // поэтому никакое allow-правило от такой блокировки не спасло бы —
            // единственный надёжный способ не дать себе выстрелить в ногу — отказать сразу.
            if (IsOwnExecutable(exeName))
            {
                Log($"[!] Отказ: попытка заблокировать само приложение ({exeName}).");
                return new NetshResult
                {
                    ExitCode = -20,
                    Error = "Нельзя заблокировать Yaromir Firewall: приложение перестанет работать",
                    Label = "само-блокировка"
                };
            }

            var settings = SettingsManager.Instance;

            // Все обращения к спискам — через потокобезопасные методы SettingsManager:
            // этот код вызывается и из UI-потока, и из таймера NetworkMonitor.
            settings.AddToBlackList(exeName);

            if (settings.RemoveFromWhiteList(exeName))
                Log($"[i] {exeName} удалён из белого списка (перемещён в чёрный).");

            var result = await AddBlockRuleInternalAsync(exeName).ConfigureAwait(false);

            if (killRunning)
                KillProcessesByName(exeName);

            return result;
        }

        public void UnblockProgram(string exeName, bool killRunning)
            => _ = Task.Run(() => UnblockProgramAsync(exeName, killRunning));

        public async Task<NetshResult> UnblockProgramAsync(string exeName, bool killRunning)
        {
            SettingsManager.Instance.RemoveFromBlackList(exeName);

            var result = await RemoveBlockRuleAsync(exeName).ConfigureAwait(false);

            if (killRunning)
                KillProcessesByName(exeName);

            if (result.Ok)
                Log($"[+] {exeName} разблокирован (удалён из чёрного списка и правила firewall).");
            else
                Log($"[!] {exeName}: разблокировка выполнена не полностью — {result.FailText}");

            return result;
        }

        /// <summary>
        /// Заблокирована ли программа.
        ///
        /// БЫЛО: запуск netsh (50–300 мс) и разбор его текста, где захардкожены
        /// строки "Не найдено правил" и "No rules found". На немецкой, испанской или
        /// серверной Windows метод отвечал НЕПРАВДУ.
        /// СТАЛО: смотрим в собственный реестр созданных правил — мгновенно, на любом языке ОС.
        /// </summary>
        public bool IsBlocked(string exeName)
        {
            if (SettingsManager.Instance.IsBlackListed(exeName))
                return true;

            return _appliedRules.ContainsKey(RuleNameFor(exeName));
        }

        private async Task<NetshResult> AddBlockRuleInternalAsync(string exeName)
        {
            try
            {
                string fullPath = FindProcessPath(exeName);
                if (string.IsNullOrEmpty(fullPath))
                {
                    Log($"[!] Не удалось найти путь к {exeName} — правило НЕ создано.");
                    return new NetshResult
                    {
                        ExitCode = -10,
                        Error = $"Файл {exeName} не найден: сначала запусти программу, потом добавь её в чёрный список",
                        Label = $"блокировка {exeName}"
                    };
                }

                Log($"[i] Путь для {exeName}: {fullPath}");

                string ruleName = RuleNameFor(exeName);

                // delete — терпимо (правила может ещё не быть), add — строго
                await NetshRunner.RunAsync(new[]
                {
                    $"advfirewall firewall delete rule name=\"{ruleName}\"",
                    $"advfirewall firewall delete rule name=\"{ruleName}_out\""
                }, $"подчистка дублей {exeName}", tolerateFailure: true).ConfigureAwait(false);

                var adds = new[]
                {
                    new RuleAdd(ruleName,
                        $"advfirewall firewall add rule name=\"{ruleName}\" dir=in action=block program=\"{fullPath}\"",
                        $"блокировка {exeName}, входящие"),
                    new RuleAdd(ruleName + "_out",
                        $"advfirewall firewall add rule name=\"{ruleName}_out\" dir=out action=block program=\"{fullPath}\"",
                        $"блокировка {exeName}, исходящие")
                };

                var result = await ApplyRulesAsync(adds, $"блокировка {exeName}").ConfigureAwait(false);

                if (result.Success)
                    Log($"[+] {exeName} заблокирован.");
                else
                    Log($"[!] {exeName}: блокировка применена не полностью — {result.FailText}");

                return result;
            }
            catch (Exception ex)
            {
                Log($"[!] Ошибка создания правила для {exeName}: {ex.Message}");
                return new NetshResult { ExitCode = -11, Error = ex.Message, Label = $"блокировка {exeName}" };
            }
        }

        public void RemoveBlockRule(string exeName)
            => _ = Task.Run(() => RemoveBlockRuleAsync(exeName));

        public async Task<NetshResult> RemoveBlockRuleAsync(string exeName)
        {
            try
            {
                string ruleName = RuleNameFor(exeName);

                var result = await NetshRunner.RunAsync(new[]
                {
                    $"advfirewall firewall delete rule name=\"{ruleName}\"",
                    $"advfirewall firewall delete rule name=\"{ruleName}_out\""
                }, $"снятие блокировки {exeName}", tolerateFailure: true).ConfigureAwait(false);

                _pathCache.TryRemove(exeName, out _);

                // Реестр трогаем только по факту. Код 0 у обеих команд = правила удалены.
                // Ненулевой код — либо правила и не было, либо удалить не вышло; различить это без
                // разбора локализованного текста нельзя, поэтому правду берём из системы сверкой.
                bool allDeleted = result.Items.Count > 0 && result.Items.All(i => i.Success);
                if (allDeleted)
                {
                    _appliedRules.TryRemove(ruleName, out _);
                    _appliedRules.TryRemove(ruleName + "_out", out _);
                }
                else
                {
                    _ = Task.Run((Action)ResyncRuleCache);
                }

                return result;
            }
            catch (Exception ex)
            {
                Log($"[!] Ошибка удаления правила для {exeName}: {ex.Message}");
                return new NetshResult { ExitCode = -12, Error = ex.Message, Label = $"снятие блокировки {exeName}" };
            }
        }

        public void RemoveAllBlockRules()
        {
            var namesBefore = GetBlockRuleNames();
            Log($"[i] Очистка: найдено правил для удаления: {namesBefore.Count} ({string.Join(", ", namesBefore)})");

            if (namesBefore.Count > 0)
            {
                // ОДИН процесс netsh на все удаления вместо N процессов
                NetshRunner.Run(
                    namesBefore.Select(n => $"advfirewall firewall delete rule name=\"{n}\""),
                    "массовое удаление правил программ",
                    tolerateFailure: true);
            }

            _pathCache.Clear();

            var namesAfter = GetBlockRuleNames();

            // Из реестра убираем только то, чего в системе после очистки действительно нет.
            foreach (var n in namesBefore.Where(n => !namesAfter.Contains(n, StringComparer.OrdinalIgnoreCase)))
                _appliedRules.TryRemove(n, out _);
            if (namesAfter.Count == 0)
            {
                Log("[+] Все правила блокировки чёрного списка удалены, проверено повторным запросом.");
            }
            else
            {
                Log($"[!] После очистки остались правила ({namesAfter.Count}): {string.Join(", ", namesAfter)} — удаление не прошло полностью!");
            }
        }

        /// <summary>
        /// Имена всех наших правил блокировки программ.
        ///
        /// БЫЛО: `line.StartsWith("Rule Name:")` — то есть разбор ЗАХАРДКОЖЕННОГО
        /// английского текста. На русской Windows там "Имя правила:", на немецкой
        /// "Regelname:" — метод возвращал пустой список, и старые правила не удалялись.
        ///
        /// СТАЛО: берём текст после первого двоеточия в строке и смотрим, начинается ли
        /// он с "Block_". Метка поля нам больше не важна — работает на любом языке ОС.
        /// </summary>
        private List<string> GetBlockRuleNames()
        {
            var names = new List<string>();
            try
            {
                var res = NetshRunner.Run(
                    new[] { "advfirewall firewall show rule name=all" },
                    "перечисление правил",
                    tolerateFailure: true);

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (string rawLine in res.Output.Split('\n'))
                {
                    string line = rawLine.Trim();
                    int colon = line.IndexOf(':');
                    if (colon < 0 || colon == line.Length - 1) continue;

                    string value = line.Substring(colon + 1).Trim();

                    if (value.StartsWith("Block_", StringComparison.OrdinalIgnoreCase) &&
                        !value.Equals("Block_All_Inbound", StringComparison.OrdinalIgnoreCase) &&
                        !value.StartsWith("Block_Internet", StringComparison.OrdinalIgnoreCase) &&
                        seen.Add(value))
                    {
                        names.Add(value);
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"[!] Не удалось перечислить правила: {ex.Message}");
            }

            return names;
        }

        /// <summary>
        /// Ищет полный путь к exe.
        ///
        /// ЧТО УБРАНО: финальный перебор ВСЕГО системного диска
        /// `Directory.GetFiles("C:\\", ..., AllDirectories)`. На живой машине это
        /// 300 тысяч – 1 миллион файлов: метод выполнялся МИНУТАМИ, а вызывался он
        /// из обработчика кнопки — то есть интерфейс намертво вис. Плюс сплошной
        /// обход диска — классический триггер эвристик антивирусов («RiskWare»).
        ///
        /// ЧТО ДОБАВЛЕНО: кэш результатов и IgnoreInaccessible (раньше одно
        /// «нет доступа» к папке обрывало весь поиск исключением).
        /// </summary>
        private string FindProcessPath(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName))
                return string.Empty;

            if (_pathCache.TryGetValue(processName, out string? cached) && File.Exists(cached))
                return cached;

            try
            {
                // 1. Самый надёжный источник — уже запущенный процесс
                foreach (var proc in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(processName)))
                {
                    try
                    {
                        string path = proc.MainModule?.FileName ?? "";
                        if (!string.IsNullOrEmpty(path) && File.Exists(path))
                        {
                            _pathCache[processName] = path;
                            return path;
                        }
                    }
                    catch { /* нет прав на процесс — пробуем дальше */ }
                    finally { proc.Dispose(); }
                }

                // 2. Типовые места установки. Пути берём из переменных окружения,
                //    а не хардкодим "C:\Program Files" — работает и на нестандартных раскладках.
                var searchPaths = new List<string>
                {
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows)
                };

                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,          // не ронять поиск на одной недоступной папке
                    MatchCasing = MatchCasing.CaseInsensitive,
                    AttributesToSkip = FileAttributes.ReparsePoint   // не уходить в симлинки и junction
                };

                foreach (var basePath in searchPaths.Where(p => !string.IsNullOrEmpty(p) && Directory.Exists(p)))
                {
                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(basePath, processName, options))
                        {
                            _pathCache[processName] = file;
                            return file;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log($"[i] Поиск {processName} в {basePath} прерван: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"[!] Ошибка поиска пути для {processName}: {ex.Message}");
            }

            Log($"[!] {processName} не найден в типовых папках установки. " +
                $"Полный перебор диска намеренно отключён: запусти программу один раз — " +
                $"путь определится по запущенному процессу.");
            return string.Empty;
        }

        // RunNetsh(string) удалён: он запускал отдельный процесс netsh.exe на каждую команду
        // и, что хуже, звал WaitForExit() ДО ReadToEnd() — при выводе больше 4 КБ
        // это классический дедлок (процесс ждёт, пока мы вычитаем pipe, мы ждём процесс).
        // Вместо него — NetshRunner (пакет команд, асинхронное чтение, таймаут, лог).

        private void KillProcessesByName(string exeName)
        {
            try
            {
                var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exeName));
                foreach (var proc in processes)
                {
                    try
                    {
                        proc.Kill();
                        proc.WaitForExit(2000);
                        Log($"[+] Процесс {proc.ProcessName} (PID: {proc.Id}) завершён.");
                    }
                    catch (Exception ex)
                    {
                        Log($"[!] Не удалось завершить процесс {exeName} (PID {proc.Id}): {ex.Message}");
                    }
                    finally
                    {
                        proc.Dispose();
                    }
                }
            }
            catch { }
        }

        public void KillProcess(int pid)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                proc.Kill();
                Log($"[+] Процесс с PID {pid} завершён.");
            }
            catch (Exception ex)
            {
                Log($"[!] Не удалось завершить процесс PID {pid}: {ex.Message}");
            }
        }

        /// <summary>
        /// Сколько правил сейчас активно.
        ///
        /// БЫЛО: каждые 5 секунд из UI-потока (MainWindow.UpdateStatus) запускался netsh
        /// и перечислял ВСЕ правила системы. На живой машине их 300–600, вывод — сотни
        /// килобайт, и всё это блокировало интерфейс на 0,3–1 с КАЖДЫЕ 5 СЕКУНД.
        /// Разбор снова шёл по захардкоженной английской строке "Rule Name:".
        ///
        /// СТАЛО: размер собственного реестра применённых правил.
        /// Ноль процессов, ноль блокировок UI, одинаково на любом языке Windows.
        /// </summary>
        public int GetRuleCount() => _appliedRules.Count;

        // ==================== Сверка реестра с реальной системой ====================

        private System.Threading.Timer? _resyncTimer;
        private int _resyncRunning;
        private static readonly TimeSpan ResyncInterval = TimeSpan.FromMinutes(5);

        // Ожидаемые правила, которых нет в системе, о которых мы уже сообщили (чтобы не спамить в лог).
        private readonly HashSet<string> _driftReported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private void StartResyncTimer()
        {
            if (!_started) return;

            _resyncTimer?.Dispose();
            _resyncTimer = new System.Threading.Timer(_ =>
            {
                try { ResyncRuleCache(); }
                catch (Exception ex) { Log($"[!] Периодическая сверка правил не удалась: {ex.Message}"); }
            }, null, ResyncInterval, ResyncInterval);
        }

        private void StopResyncTimer()
        {
            _resyncTimer?.Dispose();
            _resyncTimer = null;
        }

        /// <summary>
        /// Сверяет реестр применённых правил с тем, что РЕАЛЬНО есть в Windows Firewall
        /// (пользователь мог полазить в wf.msc, другая программа — удалить правило, netsh —
        /// молча не выполнить команду). Один вызов netsh, разбор без привязки к языку Windows.
        ///
        /// Что делает: убирает из реестра правила, которых в системе нет; добавляет найденные;
        /// пишет в лог ожидаемые правила, которых нет. Если netsh не вернул список — реестр
        /// остаётся как есть (состояние неизвестно, затирать «правду» нельзя).
        /// </summary>
        public void ResyncRuleCache()
        {
            if (Interlocked.Exchange(ref _resyncRunning, 1) == 1)
                return;   // сверка уже идёт

            try
            {
                var res = NetshRunner.Run(
                    new[] { "advfirewall firewall show rule name=all" },
                    "сверка правил с системой",
                    tolerateFailure: true);

                if (string.IsNullOrWhiteSpace(res.Output))
                {
                    Log($"[!] Сверка правил: netsh не вернул список ({res.FailText}) — реестр оставлен как есть.");
                    return;
                }

                var present = ParseOurRuleNames(res.Output);

                foreach (var key in _appliedRules.Keys.ToList())
                {
                    if (!present.Contains(key) && _appliedRules.TryRemove(key, out _))
                        Log($"[!] Сверка: правило «{key}» числилось применённым, но в системе его нет.");
                }

                foreach (var name in present)
                    _appliedRules[name] = 0;

                // Ожидаемые правила, которых нет в системе. Только сообщаем: молча чинить
                // состояние, которое пользователь мог изменить сам, было бы неуважением.
                var expected = new List<string>();
                if (_started)
                    expected.AddRange(ServiceRules);

                foreach (var exe in SettingsManager.Instance.BlackListCopy())
                {
                    string rule = RuleNameFor(exe);
                    expected.Add(rule);
                    expected.Add(rule + "_out");
                }

                lock (_driftReported)
                {
                    foreach (var name in expected)
                    {
                        if (present.Contains(name))
                            _driftReported.Remove(name);
                        else if (_driftReported.Add(name))
                            Log($"[!] Сверка: ожидаемого правила «{name}» нет в системе.");
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _resyncRunning, 0);
            }
        }

        /// <summary>
        /// Имена НАШИХ правил из вывода «show rule name=all». Метку поля («Rule Name:»,
        /// «Имя правила:» …) не читаем — берём текст после первого двоеточия.
        /// </summary>
        private static HashSet<string> ParseOurRuleNames(string output)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string rawLine in output.Split('\n'))
            {
                string line = rawLine.Trim();
                int colon = line.IndexOf(':');
                if (colon < 0 || colon == line.Length - 1) continue;

                string value = line.Substring(colon + 1).Trim();
                if (IsOurRuleName(value))
                    set.Add(value);
            }

            return set;
        }

        private static bool IsOurRuleName(string value)
        {
            if (LegacyRules.Contains(value, StringComparer.OrdinalIgnoreCase))
                return false;

            return value.StartsWith("YFW_", StringComparison.OrdinalIgnoreCase)
                || (value.StartsWith("Block_", StringComparison.OrdinalIgnoreCase)
                    && !value.StartsWith("Block_Internet", StringComparison.OrdinalIgnoreCase));
        }
    }
}
