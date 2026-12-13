using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;

namespace DaeMusicas
{
    public partial class App : Application
    {
        private Mutex _single;
        private EventWaitHandle _show;

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        /// <summary>Barra de título escura, para combinar com o tema.</summary>
        public static void DarkTitleBar(Window window)
        {
            void Apply()
            {
                var dark = 1;
                _ = DwmSetWindowAttribute(new System.Windows.Interop.WindowInteropHelper(window).Handle, 20, ref dark, sizeof(int));
            }
            window.SourceInitialized += (_, _) => Apply();
        }

        public static void Log(string message)
        {
            try { File.AppendAllText(Path.Combine(Library.DataDir, "daemusicas.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}"); }
            catch (IOException) { }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // Uma instância só: abrir de novo apenas traz a janela que está na bandeja.
            var key = "DaeMusicas-" + (uint)Library.DataDir.ToLowerInvariant().Aggregate(17, (h, c) => h * 31 + c);
            _single = new Mutex(true, key, out var first);
            _show = new EventWaitHandle(false, EventResetMode.AutoReset, key + "-show");
            var quit = new EventWaitHandle(false, EventResetMode.AutoReset, key + "-quit");
            var quitRequested = e.Args.Contains("--quit"); // usado pelo atualizador
            if (!first || quitRequested)
            {
                if (!first) (quitRequested ? quit : _show).Set();
                Shutdown();
                return;
            }

            DispatcherUnhandledException += (_, args) =>
            {
                Log(args.Exception.ToString());
                MessageBox.Show(args.Exception.Message, "DaeMusicas", MessageBoxButton.OK, MessageBoxImage.Warning);
                args.Handled = true;
            };

            var window = new MainWindow();
            _ = Sounds.Warm(); // sons do SIMP na memória, prontos para tocar
            MainWindow = window;
            ThreadPool.RegisterWaitForSingleObject(quit, (_, _) => Dispatcher.Invoke(window.Quit), null, -1, false);
            ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => Dispatcher.Invoke(window.ShowFromTray), null, -1, false);
            if (!window.Player.Settings.StartMinimized && !e.Args.Contains("--minimized")) window.Show();
        }
    }
}
