using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ModularPipelines.Helpers.Internal;

internal readonly record struct ProcessRunResult(int ExitCode, DateTimeOffset StartTime, DateTimeOffset ExitTime, bool OutputMayBeIncomplete, TimeSpan? TotalProcessorTime, long? PeakWorkingSetBytes)
{
    public TimeSpan RunTime => ExitTime - StartTime;

    public ProcessTreeResourceUsage TreeResourceUsage { get; init; }
}

internal readonly record struct ProcessTreeResourceUsage(TimeSpan? TotalProcessorTime, long? PeakCommittedMemoryBytes);

/// <summary>
/// Starts a command, streams its output to the targets, and waits for the process to exit, then drains its output for a bounded period.
/// </summary>
internal static class ProcessRunner
{
    private const int BufferSize = 4096;
    private static readonly TimeSpan ResourceSampleInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Runs the command to completion.
    /// </summary>
    /// <param name="command">The command to run.</param>
    /// <param name="standardOutput">Receives standard output.</param>
    /// <param name="standardError">Receives standard error.</param>
    /// <param name="outputEncoding">The encoding used to decode both output streams.</param>
    /// <param name="outputDrainTimeout">The time allowed for output to end after the direct child exits.</param>
    /// <param name="onStarted">Called once the process has started, before its output is read. Windows child code remains suspended until this callback returns.</param>
    /// <param name="interruptCancellationToken">
    /// Interrupts the process when canceled: SIGINT on Unix. The caller owns forceful termination.
    /// </param>
    /// <param name="standardInput">Text to write as UTF-8 before closing standard input.</param>
    /// <exception cref="OperationCanceledException">The interrupt token was canceled; thrown once the process exits.</exception>
    public static async Task<ProcessRunResult> RunAsync(
        ProcessCommand command,
        CommandOutputTarget standardOutput,
        CommandOutputTarget standardError,
        Encoding outputEncoding,
        TimeSpan outputDrainTimeout,
        Action<Process> onStarted,
        CancellationToken interruptCancellationToken,
        string? standardInput = null)
    {
        if (outputDrainTimeout != Timeout.InfiniteTimeSpan
            && (outputDrainTimeout < TimeSpan.Zero || outputDrainTimeout.TotalMilliseconds > uint.MaxValue - 1))
        {
            throw new ArgumentOutOfRangeException(nameof(outputDrainTimeout));
        }

        using var process = new Process { StartInfo = command.CreateStartInfo() };
        process.Start();
        var startTime = DateTimeOffset.Now;
        try
        {
            onStarted(process);
            if (OperatingSystem.IsWindows() && !process.HasExited)
            {
                process.SafeHandle.Resume();
            }
        }
        catch
        {
            // Disposing the Process does not end the child, and nothing would wait for it.
            TryKill(process);
            throw;
        }

        using var outputCancellation = new CancellationTokenSource();
        var outputTask = ReadOutputAsync(process, process.StandardOutput.BaseStream, standardOutput, outputEncoding, outputCancellation.Token);
        var errorTask = ReadOutputAsync(process, process.StandardError.BaseStream, standardError, outputEncoding, outputCancellation.Token);

        using var inputCancellation = CancellationTokenSource.CreateLinkedTokenSource(interruptCancellationToken);
        var inputTask = WriteInputAsync(process, standardInput, inputCancellation.Token);

        bool outputMayBeIncomplete;
        TimeSpan? totalProcessorTime;
        long? peakWorkingSetBytes;
        var interruptRegistration = interruptCancellationToken.Register(
            static state => Interrupt((Process) state!),
            process);
        await using (interruptRegistration.ConfigureAwait(false))
        {
            var exitTask = process.WaitForExitAsync(CancellationToken.None);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                (totalProcessorTime, peakWorkingSetBytes) =
                    await SampleUnixResourceUsageAsync(process, exitTask).ConfigureAwait(false);
                await exitTask.ConfigureAwait(false);
            }
            else
            {
                await exitTask.ConfigureAwait(false);
                totalProcessorTime = ReadResourceUsage(() => process.TotalProcessorTime);
                peakWorkingSetBytes = OperatingSystem.IsWindows()
                    ? ReadResourceUsage(() => ReadWindowsPeakWorkingSet(process))
                    : ReadResourceUsage(() => process.PeakWorkingSet64);
            }

            // Stop a blocked write even if a descendant still holds the stdin pipe open.
            inputCancellation.Cancel();
            // A descendant can inherit either pipe and outlive the direct child. Cancel and join the
            // readers before disposing the process or exposing buffers to the caller.
            outputCancellation.CancelAfter(outputDrainTimeout);
            var outputResultsTask = Task.WhenAll(outputTask, errorTask);
            await Task.WhenAll(inputTask, outputResultsTask).ConfigureAwait(false);
            var outputResults = await outputResultsTask.ConfigureAwait(false);
            outputMayBeIncomplete = outputResults[0] || outputResults[1];
        }

        var exitTime = DateTimeOffset.Now;
        if (interruptCancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(
                $"Command execution canceled. Underlying process ({Path.GetFileName(command.TargetFilePath)}#{process.Id}) was interrupted.",
                interruptCancellationToken);
        }

        return new ProcessRunResult(process.ExitCode, startTime, exitTime, outputMayBeIncomplete,
            totalProcessorTime, peakWorkingSetBytes);
    }

    private static async Task<(TimeSpan? CpuTime, long? PeakWorkingSet)> SampleUnixResourceUsageAsync(Process process, Task exitTask)
    {
        TimeSpan? cpuTime = null;
        long? peakWorkingSet = null;
        if (exitTask.IsCompleted)
        {
            return (cpuTime, peakWorkingSet);
        }

        try
        {
            // Refresh only the sampling instance. The original Process owns exit monitoring and pipes.
            using var sampler = Process.GetProcessById(process.Id);
            while (!exitTask.IsCompleted)
            {
                sampler.Refresh();
                var sampledCpuTime = ReadResourceUsage(() => sampler.TotalProcessorTime);
                var sampledWorkingSet = ReadResourceUsage(() => OperatingSystem.IsLinux()
                    ? sampler.PeakWorkingSet64
                    : sampler.WorkingSet64);

                // Check the original child after reading, so PID reuse cannot contribute a sample.
                if (process.HasExited)
                {
                    break;
                }

                cpuTime = sampledCpuTime ?? cpuTime;
                if (sampledWorkingSet is > 0 && (peakWorkingSet is null || sampledWorkingSet > peakWorkingSet))
                {
                    peakWorkingSet = sampledWorkingSet;
                }

                await Task.WhenAny(exitTask, Task.Delay(ResourceSampleInterval)).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // The child can disappear before the sampling instance is opened.
        }

        return (cpuTime, peakWorkingSet);
    }

    private static long ReadWindowsPeakWorkingSet(Process process)
    {
        var size = (uint) Marshal.SizeOf<ProcessMemoryCounters>();
        if (!GetProcessMemoryInfo(process.SafeHandle, out var counters, size))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return checked((long) counters.PeakWorkingSetSize);
    }

    // Query the retained handle directly: Process.PeakWorkingSet64 uses a process-list
    // snapshot that cannot be created once the process has exited.
#pragma warning disable SYSLIB1054 // Retain the existing psapi marshaling signature for this resource-reporting change.
    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(SafeProcessHandle process, out ProcessMemoryCounters counters, uint size);
#pragma warning restore SYSLIB1054

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint Size;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
    }

    // Some platforms cannot query a process after it has exited. Monitoring must never turn
    // a successful command into a failure or manufacture a zero measurement.
    private static T? ReadResourceUsage<T>(Func<T> read) where T : struct
    {
        try
        {
            return read();
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private static async Task WriteInputAsync(Process process, string? input, CancellationToken cancellationToken)
    {
        try
        {
            if (input is not null)
            {
                // Use the pipe directly: StreamWriter disposal can flush buffered data without cancellation.
                await WriteInputAsync(process.StandardInput.BaseStream, input, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
            // A command may exit without consuming all input. Preserve its exit code and diagnostics.
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The process exited or execution was canceled. RunAsync reports caller cancellation.
        }
        catch
        {
            TryKill(process);
            throw;
        }
        finally
        {
            CloseStandardInput(process);
        }
    }

    internal static async Task WriteInputAsync(Stream stream, string input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var encoder = Encoding.UTF8.GetEncoder();
        var bytes = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            var offset = 0;
            while (offset < input.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                encoder.Convert(input.AsSpan(offset), bytes.AsSpan(0, BufferSize), flush: true,
                    out var charactersUsed, out var bytesUsed, out _);
                await stream.WriteAsync(bytes.AsMemory(0, bytesUsed), cancellationToken).ConfigureAwait(false);
                offset += charactersUsed;
            }
        }
        finally
        {
            // Standard input may contain secrets. Do not leave them in a shared buffer.
            ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
        }
    }

    private static void CloseStandardInput(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The process already exited and closed its end of the pipe.
        }
    }

    private static async Task<bool> ReadOutputAsync(Process process, Stream stream, CommandOutputTarget target, Encoding encoding, CancellationToken cancellationToken)
    {
        try
        {
            using var reader = new StreamReader(
                stream,
                encoding,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: BufferSize,
                leaveOpen: true);
            var characters = new char[BufferSize];
            int charactersRead;
            while ((charactersRead = await reader.ReadAsync(characters.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                target.Append(characters.AsSpan(0, charactersRead));
            }

            target.Complete();
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            target.Complete();
            return true;
        }
        catch
        {
            // Nothing drains the pipe any more, so a still-running process could block on a full buffer.
            TryKill(process);
            throw;
        }
    }

    internal static void Interrupt(Process process)
    {
        // Windows has no SIGINT, and commands run in their own process group, so console Ctrl+C does not
        // reach them. The caller schedules forceful termination immediately on Windows.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            process.Signal(PosixSignal.SIGINT);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or PlatformNotSupportedException)
        {
            // The process already exited.
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            ProcessTree.Kill(process);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
        {
            // The process already exited or could not be terminated.
        }
    }
}
