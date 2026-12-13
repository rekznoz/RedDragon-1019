using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace RankTemp
{
    internal static class Program
    {
        internal const string InstallDriverArgument = "--activar-sensores";
        internal const string ReopenArgument = "--reabrir-sensores";
        internal const string TrayArgument = "--tray";
        internal const string SettingsPath = @"Software\RankTemp";
        private const string ShowRequestValue = "ShowRequested";
        private static readonly TimeSpan ShowRequestLifetime = TimeSpan.FromMinutes(1);

        internal static bool IsElevated()
        {
            using (var identity = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        internal static string ShowEventName { get { return @"Local\RankTemp-Mostrar-" + WindowsStartup.UserSid; } }

        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool elevated = IsElevated();
            string argument = args.Length == 1 ? args[0] : null;
            bool startInTray = argument == TrayArgument;
            bool installingDriver = argument == InstallDriverArgument && elevated;
            if (installingDriver)
                InstallSensorAccess();

            using (var instance = CreateInstanceMutex())
            {
                // The scheduled task and the reopen paths can overlap with an instance that is still closing.
                bool acquired = instance != null &&
                    TryAcquire(instance, argument == ReopenArgument || installingDriver || startInTray ? 5000 : 0);
                if (!acquired)
                {
                    if (!startInTray && !ShowRunningInstance())
                        MessageBox.Show("RankTemp ya está abierto. Puedes abrir su ventana desde la bandeja.",
                            "RankTemp", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                if (!startInTray && !installingDriver && !elevated && SensorMonitor.DriverReady)
                {
                    // Release first so the elevated instance can take over without waiting for this one.
                    instance.ReleaseMutex();
                    if (OpenWithSensorAccess(null, false)) return;
                    if (!TryAcquire(instance, 5000)) return;
                }

                try { Application.Run(new RankTempForm(!installingDriver && !startInTray, startInTray)); }
                finally { instance.ReleaseMutex(); }
            }
        }

        private static Mutex CreateInstanceMutex()
        {
            // An elevated instance and a standard one share this mutex, so the user needs explicit access to it.
            var security = new MutexSecurity();
            var user = new SecurityIdentifier(WindowsStartup.UserSid);
            security.AddAccessRule(new MutexAccessRule(user, MutexRights.FullControl, AccessControlType.Allow));
            try
            {
                bool created;
                return new Mutex(false, @"Local\RankTemp-" + WindowsStartup.UserSid, out created, security);
            }
            catch (UnauthorizedAccessException) { return null; }
        }

        private static bool TryAcquire(Mutex instance, int timeout)
        {
            try { return instance.WaitOne(timeout); }
            catch (AbandonedMutexException) { return true; }
        }

        private static bool ShowRunningInstance()
        {
            try
            {
                using (var show = EventWaitHandle.OpenExisting(ShowEventName, EventWaitHandleRights.Modify))
                    return show.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        internal static EventWaitHandle CreateShowEvent()
        {
            var security = new EventWaitHandleSecurity();
            var user = new SecurityIdentifier(WindowsStartup.UserSid);
            security.AddAccessRule(new EventWaitHandleAccessRule(user,
                EventWaitHandleRights.FullControl, AccessControlType.Allow));
            bool created;
            return new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName, out created, security);
        }

        /// <summary>
        /// Opens RankTemp with administrator rights without running an executable that a standard
        /// process could have modified. Order: the scheduled task (no UAC prompt), the protected copy in
        /// Program Files, and only when the user asks for it, this executable after a warning.
        /// </summary>
        internal static bool OpenWithSensorAccess(IWin32Window owner, bool userRequested)
        {
            if (WindowsStartup.TryRunTask())
            {
                RequestShowOnStart();
                return true;
            }

            string target = WindowsStartup.ProtectedExecutable();
            if (target == null)
            {
                if (!userRequested) return false;
                if (MessageBox.Show(owner,
                    "RankTemp se abrirá como administrador desde esta carpeta. Para no tener que hacerlo cada vez, " +
                    "activa después «Iniciar RankTemp con Windows»: guarda una copia protegida en Archivos de programa " +
                    "y abre RankTemp con permisos sin volver a preguntar.\n\n¿Quieres continuar?",
                    "RankTemp · Permisos de sensores", MessageBoxButtons.OKCancel, MessageBoxIcon.Information,
                    MessageBoxDefaultButton.Button1) != DialogResult.OK)
                    return false;
                target = Application.ExecutablePath;
            }

            try
            {
                var start = new ProcessStartInfo(target, ReopenArgument)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = Path.GetDirectoryName(target)
                };
                using (var process = Process.Start(start))
                    return process != null;
            }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode != 1223)
                    MessageBox.Show(owner, ex.Message, "RankTemp · Permisos de sensores", MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                return false;
            }
        }

        private static void RequestShowOnStart()
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(SettingsPath))
                    key.SetValue(ShowRequestValue, DateTime.UtcNow.Ticks, RegistryValueKind.QWord);
            }
            catch (SecurityException) { }
            catch (UnauthorizedAccessException) { }
        }

        /// <summary>Returns true once when a recent manual opening asked the tray instance to show its window.</summary>
        internal static bool ConsumeShowRequest()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(SettingsPath, true))
                {
                    if (key == null) return false;
                    object value = key.GetValue(ShowRequestValue);
                    if (value == null) return false;
                    key.DeleteValue(ShowRequestValue, false);
                    long ticks = Convert.ToInt64(value);
                    var age = DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc);
                    return age >= TimeSpan.Zero && age < ShowRequestLifetime;
                }
            }
            catch (SecurityException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
            catch (FormatException) { return false; }
            catch (InvalidCastException) { return false; }
        }

        /// <summary>Translates the usual serial and sensor errors into short messages for the status line.</summary>
        internal static string Describe(Exception ex)
        {
            if (ex is UnauthorizedAccessException)
                return "El puerto está en uso. Cierra CpuTemp u otra copia de RankTemp.";
            if (ex is TimeoutException)
                return "El 1019 no responde.";
            if (ex is DeviceResponseException)
                return ex.Message;
            if (ex is IOException)
                return "No se pudo usar el puerto. Comprueba que el 1019 está conectado.";
            if (ex is InvalidOperationException || ex is ObjectDisposedException || ex is NullReferenceException)
                return "La conexión con el puerto se ha cerrado.";
            return ex.Message;
        }

        private static void InstallSensorAccess()
        {
            try
            {
                int result = SensorMonitor.InstallDriver();
                if (result == 3010)
                    MessageBox.Show("Reinicia Windows para completar la activación de los sensores.",
                        "RankTemp", MessageBoxButtons.OK, MessageBoxIcon.Information);
                else if (result != 0)
                    MessageBox.Show("El instalador del controlador devolvió el código " + result + ".",
                        "RankTemp", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "RankTemp · Activar sensores", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
