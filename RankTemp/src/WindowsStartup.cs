using System;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows.Forms;
using System.Xml.Linq;

namespace RankTemp
{
    internal sealed class StartupState
    {
        public bool Enabled { get; private set; }
        public bool CanUpdate { get; private set; }

        public StartupState(bool enabled, Version installedVersion, Version runningVersion)
        {
            Enabled = enabled;
            CanUpdate = enabled && (installedVersion == null || installedVersion < runningVersion);
        }
    }

    internal static class WindowsStartup
    {
        private const int TaskMissing = unchecked((int)0x80070002);
        private const int CreateOrUpdate = 6;
        private const int InteractiveToken = 3;
        private const string SlotA = "Inicio-A";
        private const string SlotB = "Inicio-B";
        private static readonly XNamespace TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        private static readonly Version RunningVersion = typeof(WindowsStartup).Assembly.GetName().Version;
        private static readonly string InstallRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RankTemp");

        private static readonly string[] AppFiles =
        {
            "RankTemp.exe", "LibreHardwareMonitorLib.dll", "BlackSharp.Core.dll",
            "DiskInfoToolkit.dll", "HidSharp.dll", "RAMSPDToolkit-NDD.dll",
            "System.Buffers.dll", "System.Memory.dll", "System.Numerics.Vectors.dll",
            "System.Runtime.CompilerServices.Unsafe.dll"
        };

        // SHA-256 of the libraries in LibreHardwareMonitor 0.9.6 (the archive pinned in Build-RankTemp.ps1).
        // Update them together with the archive hash when the dependency changes.
        private static readonly Dictionary<string, string> LibraryHashes =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "LibreHardwareMonitorLib.dll", "6EBC194316536BA61AF5BE24508AD9FCBB2ECC685E716C12E787C79530F66BF0" },
            { "BlackSharp.Core.dll", "CAFB93AFCC8D8A367E21F619673D05C06887D8964867FED1371F02DED1CD3E23" },
            { "DiskInfoToolkit.dll", "1ACBF51B3C10C51C986CF43021680D34A2E38D9A5BA652BCFA9A1B5F7FC09800" },
            { "HidSharp.dll", "D86690EFDE30EA9179F669320F39148853793B743A98B531AFEAF30598E22F54" },
            { "RAMSPDToolkit-NDD.dll", "B6882354C7C8EC186617E421507743DBFAE09C5C1FC24CEF76A1D0C0C26651DE" },
            { "System.Buffers.dll", "2D78D770C9CB997199154AE8C018B9F1D1EFBC86729F7264DDE6DBAD2A12CAC3" },
            { "System.Memory.dll", "D5E8E4866F9CFA66F7765660F84B210198893E55335487AFE5EBDA342C0E913D" },
            { "System.Numerics.Vectors.dll", "20C2FA81B8C70D651099D762954F285FD4F942E63B2D7217C145DAB8D4B2F4C9" },
            { "System.Runtime.CompilerServices.Unsafe.dll", "08CBD7278B66F1E68425A82D4B97181A4130D93E3DD91831407ABA7212CCDACF" }
        };

        public static string UserSid
        {
            get
            {
                using (var identity = WindowsIdentity.GetCurrent())
                    return identity.User.Value;
            }
        }

        public static StartupState ReadState()
        {
            string sid = UserSid;
            object task = ReadTask(OpenTaskFolder(), sid);
            bool enabled = task != null && (bool)((dynamic)task).Enabled;
            return new StartupState(enabled, enabled ? InstalledVersion(GetExecutable(task, sid)) : null, RunningVersion);
        }

        /// <summary>
        /// Returns an executable that only administrators can modify: this one when it already runs from the
        /// protected copy, or the protected copy of the scheduled task when it is at least as new.
        /// </summary>
        public static string ProtectedExecutable()
        {
            try
            {
                string sid = UserSid;
                if (IsManagedFolder(Path.GetDirectoryName(Application.ExecutablePath), sid))
                    return Application.ExecutablePath;
                object task = ReadTask(OpenTaskFolder(), sid);
                if (task == null) return null;
                string executable = GetExecutable(task, sid);
                Version installedVersion = InstalledVersion(executable);
                return installedVersion != null && installedVersion >= RunningVersion ? executable : null;
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// Starts the protected copy through the scheduled task. The task already has administrator rights,
        /// so Windows does not show the UAC prompt.
        /// </summary>
        public static bool TryRunTask()
        {
            try
            {
                string sid = UserSid;
                object task = ReadTask(OpenTaskFolder(), sid);
                if (task == null || !(bool)((dynamic)task).Enabled) return false;
                Version installedVersion = InstalledVersion(GetExecutable(task, sid));
                if (installedVersion == null || installedVersion < RunningVersion) return false;
                ((dynamic)task).Run(null);
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>Creates a folder under Program Files\RankTemp that only administrators and SYSTEM can modify.</summary>
        internal static string CreateProtectedFolder(string name)
        {
            var security = new DirectorySecurity();
            RestrictAccess(security, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
            EnsureProtectedDirectory(InstallRoot, security);
            string path = Path.Combine(InstallRoot, name);
            EnsureProtectedDirectory(path, security);
            return path;
        }

        internal static void WriteProtectedFile(string path, byte[] content)
        {
            var fileSecurity = new FileSecurity();
            RestrictAccess(fileSecurity, InheritanceFlags.None);
            File.Delete(path);
            using (var output = new FileStream(path, FileMode.CreateNew, FileSystemRights.Write,
                FileShare.None, 4096, FileOptions.None, fileSecurity))
            {
                output.Write(content, 0, content.Length);
                output.Flush(true);
            }
        }

        internal static string Sha256(byte[] content)
        {
            using (var sha256 = SHA256.Create())
                return BitConverter.ToString(sha256.ComputeHash(content)).Replace("-", "");
        }

        public static void SetEnabled(bool enabled)
        {
            if (!Program.IsElevated()) throw new UnauthorizedAccessException("Abre RankTemp como administrador.");
            string sid = UserSid;
            object folder = OpenTaskFolder();
            if (enabled)
            {
                object task = ReadTask(folder, sid);
                RegisterStartup(folder, sid, GetExecutable(task, sid));
            }
            else
            {
                try { ((dynamic)folder).DeleteTask(TaskName(sid), 0); }
                catch (Exception ex) { if (ex.HResult != TaskMissing) throw; }
            }
        }

        public static void Update()
        {
            if (!Program.IsElevated()) throw new UnauthorizedAccessException("Abre RankTemp como administrador.");
            string sid = UserSid;
            object folder = OpenTaskFolder();
            object task = ReadTask(folder, sid);
            if (task == null || !(bool)((dynamic)task).Enabled)
                throw new InvalidOperationException("El inicio con Windows está desactivado.");
            string executable = GetExecutable(task, sid);
            Version installedVersion = InstalledVersion(executable);
            if (installedVersion != null && installedVersion >= RunningVersion) return;

            RegisterStartup(folder, sid, executable);
        }

        private static void RegisterStartup(object folder, string sid, string currentExecutable)
        {
            string executable = CopyToProgramFiles(sid, currentExecutable);
            ((dynamic)folder).RegisterTask(TaskName(sid), TaskXml(sid, executable), CreateOrUpdate,
                sid, null, InteractiveToken, null);
        }

        private static object ReadTask(object folder, string sid)
        {
            try { return ((dynamic)folder).GetTask(TaskName(sid)); }
            catch (Exception ex)
            {
                if (ex.HResult != TaskMissing) throw;
                return null;
            }
        }

        private static string GetExecutable(object task, string sid)
        {
            if (task == null) return null;
            XDocument definition = XDocument.Parse((string)((dynamic)task).Xml);
            string executable = (string)definition.Root.Elements(TaskNamespace + "Actions")
                .Elements(TaskNamespace + "Exec").Elements(TaskNamespace + "Command").SingleOrDefault();
            if (string.IsNullOrEmpty(executable) || !IsManagedFolder(Path.GetDirectoryName(executable), sid) ||
                !string.Equals(Path.GetFileName(executable), "RankTemp.exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("La tarea de RankTemp apunta a una ruta de inicio desconocida.");
            return executable;
        }

        private static Version InstalledVersion(string executable)
        {
            if (!File.Exists(executable)) return null;
            var version = FileVersionInfo.GetVersionInfo(executable);
            return new Version(version.FileMajorPart, version.FileMinorPart, version.FileBuildPart, version.FilePrivatePart);
        }

        private static bool IsManagedFolder(string folder, string sid)
        {
            string userFolder = Path.Combine(InstallRoot, sid);
            return SamePath(folder, userFolder) || SamePath(folder, Path.Combine(userFolder, SlotA)) ||
                SamePath(folder, Path.Combine(userFolder, SlotB));
        }

        private static bool SamePath(string left, string right)
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }

        private static string TaskName(string sid) { return "RankTemp-" + sid; }

        private static object OpenTaskFolder()
        {
            dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
            scheduler.Connect();
            return scheduler.GetFolder(@"\");
        }

        internal static string TaskXml(string sid, string executable)
        {
            XNamespace ns = TaskNamespace;
            return new XElement(ns + "Task", new XAttribute("version", "1.2"),
                new XElement(ns + "RegistrationInfo",
                    new XElement(ns + "Description", "Inicia RankTemp en la bandeja al iniciar sesión.")),
                new XElement(ns + "Triggers",
                    new XElement(ns + "LogonTrigger", new XElement(ns + "UserId", sid))),
                new XElement(ns + "Principals",
                    new XElement(ns + "Principal", new XAttribute("id", "User"),
                        new XElement(ns + "UserId", sid),
                        new XElement(ns + "LogonType", "InteractiveToken"),
                        new XElement(ns + "RunLevel", "HighestAvailable"))),
                new XElement(ns + "Settings",
                    new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(ns + "DisallowStartIfOnBatteries", false),
                    new XElement(ns + "StopIfGoingOnBatteries", false),
                    new XElement(ns + "ExecutionTimeLimit", "PT0S")),
                new XElement(ns + "Actions", new XAttribute("Context", "User"),
                    new XElement(ns + "Exec",
                        new XElement(ns + "Command", executable),
                        new XElement(ns + "Arguments", Program.TrayArgument),
                        new XElement(ns + "WorkingDirectory", Path.GetDirectoryName(executable)))))
                .ToString();
        }

        internal static string NextInstallFolder(string userFolder, string currentExecutable)
        {
            string first = Path.Combine(userFolder, SlotA);
            return currentExecutable != null && SamePath(Path.GetDirectoryName(currentExecutable), first)
                ? Path.Combine(userFolder, SlotB) : first;
        }

        private static string CopyToProgramFiles(string sid, string currentExecutable)
        {
            string source = Path.GetDirectoryName(Application.ExecutablePath);
            foreach (string name in AppFiles)
                if (!File.Exists(Path.Combine(source, name)))
                    throw new FileNotFoundException("Extrae el ZIP completo de RankTemp.", name);

            string userFolder = Path.Combine(InstallRoot, sid);
            string installFolder = IsManagedFolder(source, sid) ? source : NextInstallFolder(userFolder, currentExecutable);
            var security = new DirectorySecurity();
            RestrictAccess(security, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
            EnsureProtectedDirectory(InstallRoot, security);
            EnsureProtectedDirectory(userFolder, security);

            if (!SamePath(userFolder, installFolder)) EnsureProtectedDirectory(installFolder, security);

            if (!SamePath(source, installFolder))
            {
                // Read and verify every library before writing anything, so a modified file in the
                // extracted folder never reaches the copy that runs with administrator rights.
                var contents = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                foreach (string name in AppFiles)
                {
                    byte[] content = File.ReadAllBytes(Path.Combine(source, name));
                    string expected;
                    if (LibraryHashes.TryGetValue(name, out expected) && Sha256(content) != expected)
                        throw new InvalidDataException(name + " no coincide con la versión publicada. " +
                            "Vuelve a descargar y extraer el ZIP de RankTemp.");
                    contents[name] = content;
                }

                foreach (string name in AppFiles)
                    WriteProtectedFile(Path.Combine(installFolder, name), contents[name]);
            }
            return Path.Combine(installFolder, "RankTemp.exe");
        }

        private static void EnsureProtectedDirectory(string path, DirectorySecurity security)
        {
            var folder = Directory.CreateDirectory(path, security);
            if ((folder.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("La carpeta de inicio de RankTemp no puede ser un enlace.");
            folder.SetAccessControl(security);
        }

        private static void RestrictAccess(FileSystemSecurity security, InheritanceFlags inheritance)
        {
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            security.SetOwner(administrators);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl,
                inheritance, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl,
                inheritance, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute,
                inheritance, PropagationFlags.None, AccessControlType.Allow));
        }
    }
}
