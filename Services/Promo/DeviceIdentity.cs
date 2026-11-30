using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace Yaromir_Firewall_FINAL1
{
    /// <summary>
    /// Идентификатор установки (требование 1).
    ///
    /// Правила, которые нельзя нарушать:
    ///   • GUID v4, создаётся ОДИН раз на установку и больше никогда не перегенерируется;
    ///   • НЕ выводится из железа (иначе смена диска/материнки молча «сжигала» бы лицензию);
    ///   • хранится стойко: %ProgramData% переживает переустановку приложения;
    ///   • защищён контрольной суммой и имеет две резервные копии — при порче основного
    ///     файла значение восстанавливается, а не создаётся заново.
    ///
    /// Честно о границе защиты (требование 12): соль лежит в бинарнике, поэтому это
    /// защита от случайного повреждения файла и от любопытства, а не от намеренного взлома.
    /// </summary>
    public static class DeviceIdentity
    {
        // Основное хранилище: %ProgramData%\Yaromir_Firewall\device_id
        private static readonly string PrimaryPath = AppPaths.InProgramData("device_id");

        // Резервная копия №1: рядом с основной (переживает порчу основного файла)
        private static readonly string BackupPath = AppPaths.InProgramData("device_id.bak");

        // Резервная копия №2: реестр текущего пользователя (переживает удаление папки ProgramData)
        private const string RegistryKeyPath = @"Software\Yaromir_Firewall";
        private const string RegistryValueName = "DeviceId";

        // Фиксированная соль контрольной суммы. Не секрет — назначение ровно то,
        // чтобы случайная правка файла в блокноте была замечена.
        private const string ChecksumSalt = "YaromirFirewall.DeviceId.v1";

        private static readonly object Gate = new object();
        private static string? _cached;

        /// <summary>
        /// Возвращает device_id текущей установки. Потокобезопасно, результат кэшируется.
        /// </summary>
        public static string Get()
        {
            lock (Gate)
            {
                if (_cached != null)
                    return _cached;

                _cached = LoadOrCreate();
                return _cached;
            }
        }

        private static string LoadOrCreate()
        {
            AppPaths.EnsureProgramDataFolder();

            // 1. Основной файл + проверка контрольной суммы
            var fromPrimary = ReadChecksummedFile(PrimaryPath);
            if (fromPrimary != null)
            {
                AppLog.Info($"device_id загружен из основного файла (…{Mask(fromPrimary)})");
                EnsureBackups(fromPrimary);
                return fromPrimary;
            }

            // 2. Резервный файл
            var fromBackup = ReadChecksummedFile(BackupPath);
            if (fromBackup != null)
            {
                AppLog.Warn($"Основной файл device_id повреждён или отсутствует — значение восстановлено " +
                            $"из резервной копии (…{Mask(fromBackup)}).");
                WriteChecksummedFile(PrimaryPath, fromBackup);   // чиним основной файл
                WriteRegistry(fromBackup);
                return fromBackup;
            }

            // 3. Реестр HKCU
            var fromRegistry = ReadRegistry();
            if (fromRegistry != null)
            {
                AppLog.Warn($"Файлы device_id повреждены — значение восстановлено из реестра (…{Mask(fromRegistry)}).");
                WriteChecksummedFile(PrimaryPath, fromRegistry);
                WriteChecksummedFile(BackupPath, fromRegistry);
                return fromRegistry;
            }

            // 4. Ничего валидного нет ни в одном хранилище — это первая установка.
            //    Единственная точка, где идентификатор создаётся.
            var fresh = Guid.NewGuid().ToString("D", CultureInfo.InvariantCulture);
            AppLog.Ok($"Создан новый device_id (…{Mask(fresh)}) — первая установка.");

            WriteChecksummedFile(PrimaryPath, fresh);
            WriteChecksummedFile(BackupPath, fresh);
            WriteRegistry(fresh);

            return fresh;
        }

        // ==================== Файл с контрольной суммой ====================

        /// <summary>
        /// Формат файла — одна строка: "&lt;guid&gt;|&lt;sha256hex&gt;".
        /// Возвращает значение только если сумма сошлась и это валидный GUID.
        /// </summary>
        private static string? ReadChecksummedFile(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return null;

                var line = File.ReadAllText(path).Trim();
                int sep = line.IndexOf('|');
                if (sep <= 0 || sep == line.Length - 1)
                {
                    AppLog.Warn($"Файл {Path.GetFileName(path)} имеет неверный формат — пропущен.");
                    return null;
                }

                string value = line.Substring(0, sep).Trim();
                string checksum = line.Substring(sep + 1).Trim();

                if (!IsGuid(value))
                {
                    AppLog.Warn($"Файл {Path.GetFileName(path)}: значение не является GUID — пропущен.");
                    return null;
                }

                if (!FixedTimeEquals(checksum, ComputeChecksum(value)))
                {
                    AppLog.Warn($"Файл {Path.GetFileName(path)}: контрольная сумма НЕ сошлась (файл изменён вручную или повреждён).");
                    return null;
                }

                return value;
            }
            catch (Exception ex)
            {
                AppLog.Error($"Чтение {path}", ex);
                return null;
            }
        }

        private static void WriteChecksummedFile(string path, string value)
        {
            try
            {
                AppPaths.EnsureProgramDataFolder();

                string payload = value + "|" + ComputeChecksum(value);

                // Атомарная запись: если процесс убьют посередине, файл не превратится в огрызок.
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, payload, new UTF8Encoding(false));
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception ex)
            {
                AppLog.Error($"Запись {path}", ex);
            }
        }

        private static string ComputeChecksum(string value)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value + ChecksumSalt));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        /// <summary>Сравнение без утечки по времени (длина может отличаться — это не секрет, но всё же).</summary>
        private static bool FixedTimeEquals(string a, string b)
        {
            if (a.Length != b.Length)
                return false;

            return CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));
        }

        private static bool IsGuid(string value) =>
            Guid.TryParseExact(value, "D", out _) || Guid.TryParse(value, out _);

        // ==================== Реестр (резервная копия №2) ====================

        private static string? ReadRegistry()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
                var raw = key?.GetValue(RegistryValueName) as string;

                if (string.IsNullOrWhiteSpace(raw) || !IsGuid(raw))
                    return null;

                return Guid.Parse(raw).ToString("D", CultureInfo.InvariantCulture);
            }
            catch (Exception ex)
            {
                AppLog.Error("Чтение device_id из реестра", ex);
                return null;
            }
        }

        private static void WriteRegistry(string value)
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath, writable: true);
                key?.SetValue(RegistryValueName, value, RegistryValueKind.String);
            }
            catch (Exception ex)
            {
                AppLog.Error("Запись device_id в реестр", ex);
            }
        }

        private static void EnsureBackups(string value)
        {
            if (ReadChecksummedFile(BackupPath) == null)
                WriteChecksummedFile(BackupPath, value);

            if (ReadRegistry() == null)
                WriteRegistry(value);
        }

        /// <summary>Последние 4 символа — единственное, что допустимо писать в лог.</summary>
        public static string Mask(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return "----";

            return value.Length <= 4 ? "----" : value.Substring(value.Length - 4);
        }
    }
}
