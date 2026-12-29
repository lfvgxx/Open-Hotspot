// Ejecutor de procesos hijo con timeout REAL y Job Object
// kill-on-close (auditoria 2026-12-28, A-10 y A-13).
//
// Antes, sc.exe se leia con StandardOutput.ReadToEnd() ANTES de
// WaitForExit(timeout): si sc.exe se colgaba, ReadToEnd bloqueaba para
// siempre y el timeout nunca se evaluaba, con el _gate del motor
// tomado. Y los PowerShell de WinNatManager se lanzaban sin Job
// Object: si el servicio moria, el hijo podia seguir aplicando
// cambios de red huerfano, y en timeout las tareas de salida no se
// esperaban ni observaban.
//
// Este helper garantiza, para todo proceso que lance:
//  - lecturas async CONCURRENTES de stdout y stderr (sin interbloqueo
//    por buffer lleno);
//  - timeout efectivo con CTS: al vencer (o al cancelar) se mata el
//    arbol entero, se espera la salida del proceso y se esperan/
//    observan las tareas de lectura antes de devolver;
//  - en Windows, el hijo entra en un Job Object con
//    JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE cuyo handle vive en este
//    proceso: si el padre muere (cuelgue, SCM lo mata), el SO cierra
//    el handle, el job se cierra y el arbol hijo muere con el.
//    Limitacion honesta: la asignacion al job ocurre justo despues de
//    Process.Start (sin CREATE_SUSPENDED via CreateProcessW), asi
//    que un hijo que engendrara nietos en el primer instante podria
//    escapar del job; sc.exe y powershell.exe con scripts constantes
//    no hacen eso, y Kill(entireProcessTree) cubre el timeout.
//  - fuera de Windows (tests en Linux) no hay P/Invoke: se degrada a
//    timeout + Kill del arbol, sin Job Object.

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OpenHotspot.Core;

/// <summary>Resultado de un proceso hijo ejecutado con timeout.</summary>
internal sealed record ProcessRunResult(
    int ExitCode, string Stdout, string Stderr, bool TimedOut);

internal static class ProcessRunner
{
    // Tras matar el arbol, cuanto esperar a que el proceso y las
    // lecturas terminen de verdad antes de darlos por perdidos. Es un
    // limite duro: ni el timeout ni la cancelacion pueden colgar al
    // llamante mas alla de timeout + esta gracia.
    private static readonly TimeSpan KillGrace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Lanza el proceso, lee stdout/stderr concurrentemente y espera
    /// con timeout efectivo. Si vence el timeout o se cancela
    /// <paramref name="cancellationToken"/>, mata el arbol, espera la
    /// salida y devuelve <see cref="ProcessRunResult.TimedOut"/> en
    /// true (la cancelacion externa tambien se reporta asi; quien
    /// necesite distinguirla puede comprobar su propio token). Nunca
    /// bloquea mas alla de timeout + gracia de muerte. Las
    /// excepciones de arranque (ejecutable ausente, etc.) se propagan.
    /// </summary>
    public static async Task<ProcessRunResult> RunAsync(
        ProcessStartInfo startInfo, TimeSpan timeout,
        CancellationToken cancellationToken = default,
        Action<string>? warn = null)
    {
        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.CreateNoWindow = true;

        using var process = new Process { StartInfo = startInfo };
        process.Start();

        // Job Object kill-on-close: el handle se mantiene abierto
        // hasta que el hijo sale; si este proceso muere antes, el SO
        // lo cierra y el arbol hijo muere con nosotros.
        using KillOnCloseJob? job = KillOnCloseJob.TryAssign(process, warn);

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();

        bool timedOut = false;
        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(
                   cancellationToken))
        {
            timeoutCts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                timedOut = true;
                try { process.Kill(entireProcessTree: true); }
                catch { /* ya salio o sin permiso: best-effort */ }
                // Esperar la salida real, con limite duro.
                using var graceCts = new CancellationTokenSource(KillGrace);
                try
                {
                    await process.WaitForExitAsync(graceCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    warn?.Invoke(
                        $"El proceso hijo {SafeProcessName(process)} no " +
                        "confirmo su salida tras matarlo; se sigue sin el.");
                }
            }
        }

        // Esperar/observar SIEMPRE las tareas de salida (tambien en
        // timeout): sin esto quedan excepciones sin observar y los
        // pipes sin drenar. Limite duro por si un nieto heredara los
        // handles de los pipes y los mantuviera abiertos.
        string stdout = await DrainAsync(stdoutTask, warn).ConfigureAwait(false);
        string stderr = await DrainAsync(stderrTask, warn).ConfigureAwait(false);

        int exitCode;
        try { exitCode = process.HasExited ? process.ExitCode : -1; }
        catch { exitCode = -1; }
        return new ProcessRunResult(exitCode, stdout, stderr, timedOut);
    }

    /// <summary>
    /// Variante sincrona para llamantes sin async (SharedAccessService,
    /// que corre en Task.Run o en parada). Todo el trabajo interno usa
    /// ConfigureAwait(false), asi que no hay interbloqueo por contexto
    /// de sincronizacion; y el timeout interno acota el bloqueo total.
    /// </summary>
    public static ProcessRunResult Run(
        ProcessStartInfo startInfo, TimeSpan timeout,
        Action<string>? warn = null) =>
        RunAsync(startInfo, timeout, CancellationToken.None, warn)
            .GetAwaiter().GetResult();

    private static async Task<string> DrainAsync(
        Task<string> readTask, Action<string>? warn)
    {
        try
        {
            return await readTask.WaitAsync(KillGrace).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Un nieto puede haber heredado el pipe: no colgar por el.
            // Observar la tarea para que su excepcion no quede suelta.
            _ = readTask.ContinueWith(
                t => _ = t.Exception,
                TaskContinuationOptions.OnlyOnFaulted);
            warn?.Invoke(
                "La salida de un proceso hijo no se cerro tras su " +
                "salida (¿un nieto heredo el pipe?); se descarta el resto.");
            return "";
        }
        catch (Exception ex)
        {
            warn?.Invoke(
                $"No se pudo leer la salida de un proceso hijo: {ex.Message}");
            return "";
        }
    }

    private static string SafeProcessName(Process process)
    {
        try { return process.ProcessName; }
        catch { return "(desconocido)"; }
    }

    /// <summary>
    /// Job Object de Windows con JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE.
    /// Null fuera de Windows o si cualquier paso falla (degradacion
    /// segura: queda el timeout + Kill del arbol).
    /// </summary>
    private sealed class KillOnCloseJob : IDisposable
    {
        private const uint JobObjectLimitKillOnJobClose = 0x00002000;
        private const int ExtendedLimitInformationClass = 9;

        private IntPtr _handle;

        private KillOnCloseJob(IntPtr handle) => _handle = handle;

        public static KillOnCloseJob? TryAssign(
            Process process, Action<string>? warn)
        {
            if (!OperatingSystem.IsWindows())
                return null;
            IntPtr job = IntPtr.Zero;
            try
            {
                job = CreateJobObjectW(IntPtr.Zero, null);
                if (job == IntPtr.Zero)
                {
                    warn?.Invoke(
                        "No se pudo crear el Job Object para el proceso " +
                        $"hijo (error Win32 {Marshal.GetLastWin32Error()}); " +
                        "se sigue sin el.");
                    return null;
                }

                var limits = new JobObjectExtendedLimitInformation
                {
                    BasicLimitInformation = new JobObjectBasicLimitInformation
                    {
                        LimitFlags = JobObjectLimitKillOnJobClose,
                    },
                };
                int size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
                IntPtr buffer = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(limits, buffer, false);
                    if (!SetInformationJobObject(
                            job, ExtendedLimitInformationClass,
                            buffer, (uint)size))
                    {
                        warn?.Invoke(
                            "No se pudo configurar el Job Object " +
                            "kill-on-close (error Win32 " +
                            $"{Marshal.GetLastWin32Error()}); se sigue sin el.");
                        CloseHandle(job);
                        return null;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }

                if (process.HasExited)
                {
                    CloseHandle(job);
                    return null;
                }
                if (!AssignProcessToJobObject(job, process.Handle))
                {
                    // Tipico si ya estamos dentro de un job sin
                    // breakaway permitido en Windows antiguo.
                    warn?.Invoke(
                        "No se pudo asignar el proceso hijo a un Job " +
                        "Object kill-on-close (error Win32 " +
                        $"{Marshal.GetLastWin32Error()}); si este proceso " +
                        "muere, el hijo podria quedar huerfano.");
                    CloseHandle(job);
                    return null;
                }
                return new KillOnCloseJob(job);
            }
            catch (Exception ex)
            {
                if (job != IntPtr.Zero)
                {
                    try { CloseHandle(job); } catch { /* best-effort */ }
                }
                warn?.Invoke(
                    "Job Object kill-on-close no disponible para el " +
                    $"proceso hijo ({ex.Message}); se sigue sin el.");
                return null;
            }
        }

        public void Dispose()
        {
            IntPtr handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
            if (handle != IntPtr.Zero)
            {
                // Al cerrar el ultimo handle del job, Windows mata lo
                // que quede dentro: si el hijo ya salio, no queda nada.
                try { CloseHandle(handle); } catch { /* best-effort */ }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        // OJO (leccion CreateNamedPipeW/CreateFileW, fase 2): el export
        // real lleva sufijo W; EntryPoint exacto + ExactSpelling=true
        // para no buscar un nombre inexistente. SetInformationJobObject,
        // AssignProcessToJobObject y CloseHandle NO tienen variante
        // A/W: su nombre exacto es ese.
        [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW",
            SetLastError = true, CharSet = CharSet.Unicode,
            ExactSpelling = true)]
        private static extern IntPtr CreateJobObjectW(
            IntPtr jobAttributes, string? name);

        [DllImport("kernel32.dll", EntryPoint = "SetInformationJobObject",
            SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(
            IntPtr job, int infoClass, IntPtr info, uint infoLength);

        [DllImport("kernel32.dll", EntryPoint = "AssignProcessToJobObject",
            SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(
            IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", EntryPoint = "CloseHandle",
            SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
