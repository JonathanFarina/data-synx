using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Wckdrzr.DataSynx.Common.Objects;

namespace Wckdrzr.DataSynx.Common.Helper
{
    public static class Logging
    {
        private static bool _isInitialised;
        private static string _filename;
        private static string _service = "Unknown";

        public static long MaxLogfileSize { get; set; } = 5000000;
        public static LogLevel LoggingLevel { get; set; }
        public static LogOutput LoggingOutput { get; set; }

        public static string LogFilename { get; set; }

        static Logging()
        {
            _isInitialised = false;
        }

        public static void Initialise(string service, LogOutput logOutput, LogLevel logLevel)
        {
            _service = service;

            LogFilename = SetLogFilename();

            LoggingLevel = logLevel;
            LoggingOutput = logOutput;

            Console.WriteLine($"Logging Initialised - Output to: {logOutput.ToString()}, Log Level: {logLevel.ToString()}");
            _isInitialised = true;
        }

        public static void Initialise(LogOutput logOutput, LogLevel logLevel)
        {
            _service = null;

            LogFilename = SetLogFilename();

            LoggingLevel = logLevel;
            LoggingOutput = logOutput;

            Console.WriteLine($"Logging Initialised - Output to: {logOutput.ToString()}, Log Level: {logLevel.ToString()}");
            _isInitialised = true;
        }

        public static void Log(string message, LogLevel level)
        {
            if (!_isInitialised && LoggingOutput == LogOutput.File)
            {
                throw new Exception("Logging to file requires a service name to be defined before logging can begin.  Did you forget to call initialise?");
            }
            else if (!_isInitialised)
            {
                Initialise(LogOutput.Console, level);
            }

            message = FormatMessage(message, level);

            if (LoggingLevel > level)
                return;

            switch (LoggingOutput)
            {
                case LogOutput.Console:
                    WriteToConsole(message, level);
                    break;
                case LogOutput.File:
                    WriteToFile(message, level);
                    break;
                case LogOutput.Service:
                default:
                    break;
            }
        }

        public static void LogError(string message, object ErroObject)
        {
            if (!_isInitialised)
            {
                Initialise("data-watchdog", LogOutput.Console, LogLevel.Info); //do a default init
            }

            var _holdingFilename = LogFilename;
            LogFilename = $"data-watchdog-{_service}-error-{DateTimeOffset.Now.ToUnixTimeSeconds()}.log";

            string error = System.Text.Json.JsonSerializer.Serialize(ErroObject);
            WriteToFile(message, LogLevel.Error);
            WriteToFile(error, LogLevel.Error);

            LogFilename = _holdingFilename;
        }

        public static void LogError(string message)
        {
            LogError(message, "[No Object dump provided]");
        }

        public static void GasparError(string message)
        {
            Log(message, LogLevel.Error);
        }

        private static async Task WriteToFile(string message, LogLevel logLevel)
        {
            message = FormatMessage(message, logLevel);

            try
            {
                if (IsMaxFileSize())
                {
                    //Log file size has been reached, we need to roll the log
                    SetLogFilename();
                }

                await using StreamWriter sw = File.AppendText(LogFilename);
                await sw.WriteLineAsync(message);
            }
            catch (Exception ex)
            {
                LoggingOutput = LogOutput.Console;
                if (ex.InnerException is UnauthorizedAccessException || ex.InnerException is DirectoryNotFoundException)
                {
                    Log("Write to filesystem failed!! There seems to be an access issue.", LogLevel.Error);
                }
                else
                {
                    Log($"Write to filesystem failed!! Unknown issue: {ex.Message}", LogLevel.Error);
                }
            }
        }

        private static bool IsMaxFileSize()
        {
            if (!Directory.Exists(Path.GetDirectoryName(LogFilename)))
            {
                throw new DirectoryNotFoundException();
            }
            else if (File.Exists(LogFilename))
            {
                long currentLength = new FileInfo(LogFilename).Length;
                return currentLength > MaxLogfileSize ? true : false;
            }
            throw new FileNotFoundException(); //we should never get here but just in case!
        }

        /// <summary>
        /// In order to ensure we have sequential filenames for logging, we use epoc as the log file name
        /// this needs to be recalculated once we reach the capacity of the log file, hence this method.
        /// </summary>
        /// <returns>log filename</returns>

        private static string SetLogFilename()
        {
            var _fileNameEnding = DateTimeOffset.Now.ToUnixTimeSeconds().ToString();
            return $"data-synx-{_service}-{_fileNameEnding}.log";
        }

        private static void WriteToConsole(string message, LogLevel level)
        {
            var currentColour = Console.ForegroundColor;

            Console.ForegroundColor = level switch
            {
                LogLevel.Debug => ConsoleColor.DarkBlue,
                LogLevel.Error => ConsoleColor.Red,
                LogLevel.Warn => ConsoleColor.Yellow,
                LogLevel.Info => ConsoleColor.Gray,
                _ => Console.ForegroundColor
            };

            Console.WriteLine(message);

            Console.ForegroundColor = currentColour;
        }

        private static string FormatMessage(string message, LogLevel logLevel)
        {
            return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " | " + logLevel.ToString().PadRight(8) + "| " + message;
        }

    }
}
