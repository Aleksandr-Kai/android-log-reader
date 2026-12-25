using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AndroidLogReader
{
    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                Report(e.ExceptionObject);
            };
            Application.ThreadException += delegate(object s, System.Threading.ThreadExceptionEventArgs e)
            {
                Report(e.Exception);
            };
            try { Run(); }
            catch (Exception e) { Report(e); }
        }

        // Отдельный метод, чтобы ошибки загрузки кода тоже попадали в catch выше.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Run()
        {
            SetProcessDPIAware(); // чёткий текст при масштабе экрана больше 100 %
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(null));
        }

        /// <summary>Пишет ошибку в файл и показывает её, чтобы сбой не был молчаливым.</summary>
        static void Report(object error)
        {
            string file = Path.Combine(Path.GetTempPath(), "AndroidLogReader-error.log");
            string text = DateTime.Now + Environment.NewLine + Environment.OSVersion +
                          ", .NET " + Environment.Version + Environment.NewLine + error;
            try { File.WriteAllText(file, text); }
            catch (Exception) { file = "(файл не записан)"; }
            MessageBox.Show(text + Environment.NewLine + Environment.NewLine + "Сохранено в " + file,
                "Android Log Reader: ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
