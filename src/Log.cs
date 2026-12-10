using System;
using System.IO;
using System.Runtime.InteropServices;

namespace TmntSavestates
{
    static class Log
    {
        public static string Folder = AppDomain.CurrentDomain.BaseDirectory;
        public static bool Quiet; // (a test run: no message boxes)

        public static string File => Path.Combine(Folder, "speedtools.log");

        public static void Start()
        {
            try { System.IO.File.WriteAllText(File, ""); }
            catch (Exception) { }
        }

        public static void Write(string line)
        {
            try { System.IO.File.AppendAllText(File, DateTime.Now.ToString("HH:mm:ss.fff ") + line + Environment.NewLine); }
            catch (Exception) { }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int MessageBox(IntPtr owner, string text, string caption, uint type);

        public static void Tell(string message)
        {
            Write(message);
            if (!Quiet)
                MessageBox(IntPtr.Zero, message, "TMNT Speed Tools", 0x30);
        }
    }
}
