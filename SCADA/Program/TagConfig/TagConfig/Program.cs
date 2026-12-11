using System;
using System.Windows.Forms;
using DatabaseLib;
using System.Threading;

namespace TagConfig
{
    static class Program
    {
        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.ThreadException += new ThreadExceptionEventHandler(Application_ThreadException);
            Application.Run(new Form1());
        }

        static void Application_ThreadException(object sender, ThreadExceptionEventArgs e)
        {
            AddErrorLog(e.Exception);
        }

        public static int MAXCONDITIONID = 0;

        public static void AddErrorLog(Exception e)
        {
            DiagnosticLog.Write("TagConfig", e.ToString());
        }
    }
}
