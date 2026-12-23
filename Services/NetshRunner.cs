using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Yaromir_Firewall_FINAL1
{
    /// <summary>
    /// Результат ОДНОЙ команды из пакета. Нужен, чтобы вызывающий код знал, какое именно
    /// правило система приняла, а какое — нет (итоговый код пакета этого не говорит).
    /// </summary>
    public sealed class NetshCommandResult
    {
        public string Command { get; init; } = string.Empty;
        public int ExitCode { get; init; }
        public string Output { get; init; } = string.Empty;
        public string Error { get; init; } = string.Empty;

        public bool Success => ExitCode == 0;

        public string FailText
        {
            get
            {
                string text = (string.IsNullOrWhiteSpace(Error) ? Output : Error).Trim();
                return text.Length == 0 ? $"netsh вернул код {ExitCode}" : text;
            }
        }
    }

    /// <summary>
    /// Результат одного запуска netsh.exe.
    /// </summary>
    public sealed class NetshResult
    {
        public int ExitCode { get; init; }
        public string Output { get; init; } = string.Empty;
        public string Error { get; init; } = string.Empty;
        public IReadOnlyList<string> Commands { get; init; } = Array.Empty<string>();

        /// <summary>Результаты команд по отдельности (в порядке выполнения; при сбое запуска может быть пусто).</summary>
        public IReadOnlyList<NetshCommandResult> Items { get; init; } = Array.Empty<NetshCommandResult>();

        /// <summary>Человеческая метка пакета — попадает в лог, чтобы было понятно, ЧТО именно упало.</summary>
        public string Label { get; init; } = string.Empty;

        /// <summary>
        /// true = отказ ожидаемый (например, delete правила, которого и так нет).
        /// В лог пишется как информация, а не как авария.
        /// </summary>
        public bool Tolerated { get; init; }

        /// <summary>netsh завершился с кодом 0.</summary>
        public bool Success => ExitCode == 0;

        /// <summary>
        /// То, что должны проверять вызывающие: «всё в порядке ИЛИ отказ ожидаемый».
        /// Пример ожидаемого отказа — delete правила, которого и так не существует
        /// (netsh вернёт код 1). Без этого свойства UI показывал бы ложные ошибки
        /// при обычной разблокировке программы.
        /// </summary>
        public bool Ok => Success || Tolerated;

        /// <summary>Человекочитаемая причина отказа (для лога и для MessageBox).</summary>
        public string FailText
        {
            get
            {
                string text = string.IsNullOrWhiteSpace(Error) ? Output : Error;
                text = text.Trim();
                return text.Length == 0 ? $"netsh вернул код {ExitCode}" : text;
            }
        }
    }

    /// <summary>
    /// Запускает пакет команд netsh, каждую — отдельным процессом с аргументами командной строки.
    ///
    /// ВАЖНО: раньше пакет шёл через «netsh -f script.nsh» со скриптом в UTF-16. netsh такой
    /// скрипт не понимает: вместо команды он видит мусор и отвечает «Команда ... не найдена»
    /// (в логе — кракозябры). Отказ delete при этом помечен как «ожидаемый» и маскировал
    /// проблему, а каждый add падал. Аргументы процесса передаются в Unicode (CreateProcessW),
    /// поэтому кириллица в путях работает, а скрипт-файл не нужен вообще.
    ///
    /// Что сохранено:
    ///   1. Очередь команд сериализована (Base Filtering Engine не любит параллельность).
    ///   2. Вывод читается асинхронно, ДО WaitForExit — классический дедлок при
    ///      переполнении pipe-буфера (4 КБ) исключён.
    ///   3. Есть таймаут: если netsh завис, мы не висим вместе с ним вечно.
    ///   4. Ошибки возвращаются наружу (событие Completed + NetshResult), а не тонут в catch { }.
    /// </summary>
    public static class NetshRunner
    {
        // Параллельные обращения к Base Filtering Engine Windows не любит —
        // очередь команд сериализуем.
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);

        private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);

        // netsh пишет в OEM-кодовой странице консоли (cp866 для русской Windows).
        // В .NET Core такие кодировки доступны только после регистрации провайдера.
        private static readonly Encoding OemEncoding = CreateOemEncoding();

        private static Encoding CreateOemEncoding()
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            }
            catch
            {
                return Encoding.UTF8;
            }
        }

        /// <summary>Сначала строгий UTF-8, иначе — OEM-страница. Кракозябр в логе больше нет.</summary>
        private static string Decode(byte[] bytes)
        {
            if (bytes.Length == 0) return string.Empty;
            try { return new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException) { return OemEncoding.GetString(bytes); }
        }

        /// <summary>Срабатывает после КАЖДОГО запуска netsh — сюда подключается логгер.</summary>
        public static event Action<NetshResult>? Completed;

        /// <summary>
        /// Асинхронно выполнить пакет команд netsh. UI-поток не блокирует.
        /// </summary>
        public static async Task<NetshResult> RunAsync(
            IEnumerable<string> commands,
            string label = "",
            bool tolerateFailure = false,
            CancellationToken ct = default)
        {
            var list = commands
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .ToList();

            if (list.Count == 0)
                return new NetshResult { ExitCode = 0, Commands = list, Label = label, Tolerated = tolerateFailure };

            await Gate.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                return await ExecuteAsync(list, label, tolerateFailure, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var res = new NetshResult { ExitCode = -3, Error = ex.Message, Commands = list, Label = label, Tolerated = tolerateFailure };
                Completed?.Invoke(res);
                return res;
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>
        /// Синхронная обёртка. Использовать ТОЛЬКО там, где уже нет UI-потока
        /// (например, App.OnExit). В обработчиках кнопок — только RunAsync.
        /// </summary>
        public static NetshResult Run(IEnumerable<string> commands, string label = "", bool tolerateFailure = false)
        {
            try
            {
                return RunAsync(commands, label, tolerateFailure).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                return new NetshResult { ExitCode = -4, Error = ex.Message, Label = label, Tolerated = tolerateFailure };
            }
        }

        private static async Task<NetshResult> ExecuteAsync(
            List<string> list, string label, bool tolerateFailure, CancellationToken ct)
        {
            // Общий таймаут на весь пакет: 20 с + по 2 с на каждую команду сверх первой.
            var budget = DefaultTimeout + TimeSpan.FromSeconds(2 * Math.Max(0, list.Count - 1));
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(budget);

            int exitCode = 0;
            var output = new StringBuilder();
            var error = new StringBuilder();
            var items = new List<NetshCommandResult>();

            try
            {
                foreach (var command in list)
                {
                    var one = await RunOneAsync(command, cts.Token).ConfigureAwait(false);

                    if (one.ExitCode == -1)
                        return Finish(new NetshResult { ExitCode = -1, Error = "Не удалось запустить netsh.exe", Commands = list, Label = label, Tolerated = tolerateFailure });

                    items.Add(new NetshCommandResult
                    {
                        Command = command,
                        ExitCode = one.ExitCode,
                        Output = one.Output,
                        Error = one.Error
                    });

                    if (one.Output.Length > 0) output.AppendLine(one.Output.TrimEnd());
                    if (one.Error.Length > 0) error.AppendLine(one.Error.TrimEnd());

                    // Как и раньше при скрипте: падение одной команды не отменяет остальные,
                    // итоговый код — код первой упавшей.
                    if (one.ExitCode != 0 && exitCode == 0)
                        exitCode = one.ExitCode;
                }

                return Finish(new NetshResult
                {
                    ExitCode = exitCode,
                    Output = output.ToString(),
                    Error = error.ToString(),
                    Commands = list,
                    Items = items,
                    Label = label,
                    Tolerated = tolerateFailure
                });
            }
            catch (OperationCanceledException)
            {
                return Finish(new NetshResult
                {
                    ExitCode = -2,
                    Error = $"netsh не завершился за {budget.TotalSeconds:0} с — процесс убит",
                    Commands = list,
                    Items = items,
                    Label = label,
                    Tolerated = tolerateFailure
                });
            }
            catch (Exception ex)
            {
                return Finish(new NetshResult { ExitCode = -3, Error = ex.Message, Commands = list, Label = label, Tolerated = tolerateFailure });
            }
        }

        /// <summary>Один запуск netsh.exe: команда уходит строкой аргументов (Unicode).</summary>
        private static async Task<(int ExitCode, string Output, string Error)> RunOneAsync(string command, CancellationToken token)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = command,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var process = new Process { StartInfo = psi };

            try
            {
                if (!process.Start())
                    return (-1, string.Empty, string.Empty);

                // ВАЖНО: начинаем вычитывать потоки СРАЗУ, до ожидания завершения.
                // Читаем сырые байты и декодируем сами — кодировка вывода netsh не гарантирована.
                var stdoutTask = ReadAllBytesAsync(process.StandardOutput.BaseStream);
                var stderrTask = ReadAllBytesAsync(process.StandardError.BaseStream);

                await process.WaitForExitAsync(token).ConfigureAwait(false);

                string stdout = Decode(await stdoutTask.ConfigureAwait(false));
                string stderr = Decode(await stderrTask.ConfigureAwait(false));

                return (process.ExitCode, stdout, stderr);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                throw;
            }
        }

        private static async Task<byte[]> ReadAllBytesAsync(Stream stream)
        {
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms).ConfigureAwait(false);
            return ms.ToArray();
        }

        private static NetshResult Finish(NetshResult result)
        {
            try { Completed?.Invoke(result); } catch { /* подписчик не должен ронять раннер */ }
            return result;
        }

        private static void TryKill(Process p)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        }

    }
}
