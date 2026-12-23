namespace DotNetBundleStudio
{
    internal static class Program
    {
        /// <summary>
        ///  The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main()
        {
            // To customize application configuration such as set high DPI settings or default font,
            // see https://aka.ms/applicationconfiguration.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, e) =>
            {
                Diagnostics.Write("UI exception: " + e.Exception);
                MessageBox.Show("An unexpected error occurred. See crash.log. The application will close.", "DotNet Bundle Studio", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Application.Exit();
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Diagnostics.Write("Unhandled exception: " + e.ExceptionObject + "; terminating=" + e.IsTerminating);
            TaskScheduler.UnobservedTaskException += (_, e) => Diagnostics.Write("Unobserved task: " + e.Exception);
            Diagnostics.Write("Session started");
            try
            {
                ApplicationConfiguration.Initialize();
                Application.Run(new MainForm());
                Diagnostics.Write("Session ended normally");
            }
            catch (Exception ex) { Diagnostics.Write("Fatal: " + ex); throw; }
        }
    }
}