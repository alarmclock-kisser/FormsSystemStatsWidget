namespace FormsSystemStatsWidget.Forms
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
            ApplicationConfiguration.Initialize();

            // Prevent unhandled UI exceptions (e.g. from model scanning) from
            // taking down the whole app before the window is shown.
            Application.ThreadException += (sender, e) =>
            {
                System.Windows.Forms.MessageBox.Show(
                    "An unhandled UI exception occurred:\n" + e.Exception,
                    "FSSWidget - UI Exception",
                    System.Windows.Forms.MessageBoxButtons.OK,
                    System.Windows.Forms.MessageBoxIcon.Error);
            };
            AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
            {
                System.Windows.Forms.MessageBox.Show(
                    "An unhandled exception occurred:\n" + e.ExceptionObject,
                    "FSSWidget - Unhandled Exception",
                    System.Windows.Forms.MessageBoxButtons.OK,
                    System.Windows.Forms.MessageBoxIcon.Error);
            };

            Application.Run(new WindowWidget());
        }
    }
}