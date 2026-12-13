using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.PawnIo;

namespace RankTemp
{
    internal sealed class SensorReading
    {
        public string Id { get; private set; }
        public string Name { get; private set; }
        public bool IsTemperature { get; private set; }
        public float? Value { get; private set; }

        public SensorReading(string id, string name, bool isTemperature, float? value)
        {
            Id = id;
            Name = name;
            IsTemperature = isTemperature;
            Value = value;
        }

        public override string ToString() { return Name; }
    }

    internal sealed class SensorMonitor : IDisposable
    {
        private Computer computer;
        private int failures;
        private DateTime retryAt;
        private string lastError;
        private const string SetupHash = "1F519A22E47187F70A1379A48CA604981C4FCF694F4E65B734AAA74A9FBA3032";
        private static readonly string SetupPath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory, "controlador", "PawnIO_setup.exe");

        public static bool DriverReady
        {
            get { return PawnIo.IsInstalled && PawnIo.Version.Major >= 2; }
        }

        public static bool HasBundledDriver { get { return File.Exists(SetupPath); } }

        public static int InstallDriver()
        {
            // Verify the bytes in memory and run them from a folder that only administrators can modify,
            // so neither the installer nor a DLL placed next to it can be swapped after the check.
            byte[] installer = File.ReadAllBytes(SetupPath);
            if (WindowsStartup.Sha256(installer) != SetupHash)
                throw new IOException("El controlador incluido no coincide con el original.");

            string folder = WindowsStartup.CreateProtectedFolder("PawnIO-instalador");
            string setupPath = Path.Combine(folder, "PawnIO_setup.exe");
            try
            {
                WindowsStartup.WriteProtectedFile(setupPath, installer);
                using (var setup = Process.Start(new ProcessStartInfo(setupPath, "-install -silent")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = folder
                }))
                {
                    if (setup == null) throw new IOException("No se pudo iniciar la instalación del controlador.");
                    setup.WaitForExit();
                    return setup.ExitCode;
                }
            }
            finally
            {
                try { Directory.Delete(folder, true); }
                catch (IOException) { /* A later installation overwrites it. */ }
                catch (UnauthorizedAccessException) { }
            }
        }

        public SensorReading[] Read()
        {
            // Opening LibreHardwareMonitor enumerates the hardware and loads the PawnIO modules. After a
            // failure, wait longer between attempts instead of reopening it every second.
            if (computer == null && failures > 0 && DateTime.UtcNow < retryAt)
                throw new IOException(lastError);

            try
            {
                if (computer == null)
                {
                    computer = new Computer { IsCpuEnabled = true, IsMotherboardEnabled = true };
                    computer.Open();
                }

                var readings = new List<SensorReading>();
                foreach (IHardware hardware in computer.Hardware) ReadHardware(hardware, readings);
                failures = 0;
                return readings.OrderBy(sensor => sensor.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(sensor => sensor.Id, StringComparer.Ordinal).ToArray();
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
                retryAt = DateTime.UtcNow + RetryDelay(++failures);
                try { Dispose(); }
                catch (Exception) { /* Keep the original sensor error. */ }
                throw;
            }
        }

        internal static TimeSpan RetryDelay(int failures)
        {
            int[] seconds = { 2, 5, 15, 30, 60 };
            return TimeSpan.FromSeconds(seconds[Math.Min(Math.Max(failures, 1), seconds.Length) - 1]);
        }

        private static void ReadHardware(IHardware hardware, List<SensorReading> readings)
        {
            hardware.Update();
            foreach (ISensor sensor in hardware.Sensors)
            {
                bool isCpuTemperature = hardware.HardwareType == HardwareType.Cpu &&
                    sensor.SensorType == SensorType.Temperature;
                if (!isCpuTemperature && sensor.SensorType != SensorType.Fan) continue;
                readings.Add(new SensorReading(sensor.Identifier.ToString(), sensor.Name + " · " + hardware.Name,
                    isCpuTemperature, Normalize(sensor.Value, isCpuTemperature)));
            }

            foreach (IHardware child in hardware.SubHardware) ReadHardware(child, readings);
        }

        internal static float? Normalize(float? value, bool isTemperature)
        {
            if (!value.HasValue || float.IsNaN(value.Value) || float.IsInfinity(value.Value) ||
                value.Value < 0 || (isTemperature && value.Value == 0))
                return null;
            return value;
        }

        public void Dispose()
        {
            var instance = computer;
            computer = null;
            if (instance != null) instance.Close();
        }
    }
}
