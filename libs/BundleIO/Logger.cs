using System;

namespace AssetStudio
{
    public static class Logger
    {
        public static void Info(string message) => Console.Error.WriteLine($"[info] {message}");
        public static void Warning(string message) => Console.Error.WriteLine($"[warn] {message}");
        public static void Error(string message) => Console.Error.WriteLine($"[err ] {message}");
        public static void Warning(Exception e) => Console.Error.WriteLine($"[warn] {e.Message}");
        public static void Error(Exception e) => Console.Error.WriteLine($"[err ] {e}");
    }
}
