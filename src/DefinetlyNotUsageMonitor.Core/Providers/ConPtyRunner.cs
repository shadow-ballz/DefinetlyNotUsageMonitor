using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace DefinetlyNotUsageMonitor.Core.Providers;

public sealed record ConPtyResult(int ExitCode, string Stdout);

/// <summary>
/// Executes CLI tools inside a hidden Windows Pseudo Console (ConPTY) attached to a Job Object
/// so console-dependent binaries run without flashing a window and never leak child processes.
/// </summary>
public static class ConPtyRunner
{
    public static Task<ConPtyResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        return Task.Run(() => RunCore(executable, arguments, timeout, ct), ct);
    }

    internal static string BuildCommandLine(string executable, IReadOnlyList<string> arguments)
    {
        var sb = new StringBuilder();
        AppendQuotedArgument(sb, executable);
        foreach (var arg in arguments)
        {
            sb.Append(' ');
            AppendQuotedArgument(sb, arg);
        }

        return sb.ToString();
    }

    private static void AppendQuotedArgument(StringBuilder sb, string arg)
    {
        if (arg.Length > 0 && !arg.Any(c => char.IsWhiteSpace(c) || c == '"'))
        {
            sb.Append(arg);
            return;
        }

        sb.Append('"');
        var backslashes = 0;
        foreach (var ch in arg)
        {
            if (ch == '\\')
            {
                backslashes++;
            }
            else if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(ch);
            }
        }

        if (backslashes > 0)
        {
            sb.Append('\\', backslashes * 2);
        }

        sb.Append('"');
    }

    private static ConPtyResult RunCore(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("ConPtyRunner is only supported on Windows.");
        }

        IntPtr hPc = IntPtr.Zero;
        IntPtr attrList = IntPtr.Zero;
        IntPtr ptyInRead = IntPtr.Zero, ptyInWrite = IntPtr.Zero;
        IntPtr ptyOutRead = IntPtr.Zero, ptyOutWrite = IntPtr.Zero;
        IntPtr outRead = IntPtr.Zero, outWrite = IntPtr.Zero;
        IntPtr errRead = IntPtr.Zero, errWrite = IntPtr.Zero;
        IntPtr inRead = IntPtr.Zero, inWrite = IntPtr.Zero;
        IntPtr hJob = IntPtr.Zero;
        IntPtr hProcess = IntPtr.Zero;
        IntPtr hThread = IntPtr.Zero;
        Thread? ptyDrain = null;
        Thread? errDrain = null;
        Thread? outDrain = null;

        try
        {
            var saInherit = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                bInheritHandle = true,
            };

            CreatePipeOrThrow(out ptyInRead, out ptyInWrite, IntPtr.Zero);
            CreatePipeOrThrow(out ptyOutRead, out ptyOutWrite, IntPtr.Zero);
            CreatePipeWithSaOrThrow(out outRead, out outWrite, ref saInherit);
            CreatePipeWithSaOrThrow(out errRead, out errWrite, ref saInherit);
            CreatePipeWithSaOrThrow(out inRead, out inWrite, ref saInherit);

            SetHandleInformation(outRead, HANDLE_FLAG_INHERIT, 0);
            SetHandleInformation(errRead, HANDLE_FLAG_INHERIT, 0);
            SetHandleInformation(inWrite, HANDLE_FLAG_INHERIT, 0);
            CloseAndClear(ref inWrite);

            int hr = CreatePseudoConsole(new COORD(80, 25), ptyInRead, ptyOutWrite, 0, out hPc);
            if (hr != 0)
            {
                throw new Win32Exception(hr, $"CreatePseudoConsole failed with HRESULT 0x{hr:X8}.");
            }

            CloseAndClear(ref ptyInRead);
            CloseAndClear(ref ptyOutWrite);

            IntPtr attrSize = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrSize);
            attrList = Marshal.AllocHGlobal(attrSize);
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref attrSize))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            if (!UpdateProcThreadAttribute(
                    attrList,
                    0,
                    (IntPtr)PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                    hPc,
                    (IntPtr)IntPtr.Size,
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            hJob = CreateJobObjectW(IntPtr.Zero, null);
            if (hJob == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var jobInfo = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
                },
            };

            if (!SetInformationJobObject(
                    hJob,
                    JobObjectExtendedLimitInformation,
                    ref jobInfo,
                    (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var si = new STARTUPINFOEXW();
            si.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEXW>();
            si.StartupInfo.dwFlags = STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW;
            si.StartupInfo.wShowWindow = SW_HIDE;
            si.StartupInfo.hStdInput = inRead;
            si.StartupInfo.hStdOutput = outWrite;
            si.StartupInfo.hStdError = errWrite;
            si.lpAttributeList = attrList;

            var cmdLine = BuildCommandLine(executable, arguments);
            if (!CreateProcessW(
                    null,
                    cmdLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    true,
                    EXTENDED_STARTUPINFO_PRESENT | CREATE_SUSPENDED,
                    IntPtr.Zero,
                    null,
                    ref si,
                    out var pi))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            hProcess = pi.hProcess;
            hThread = pi.hThread;

            CloseAndClear(ref inRead);
            CloseAndClear(ref outWrite);
            CloseAndClear(ref errWrite);

            if (!AssignProcessToJobObject(hJob, hProcess))
            {
                CloseAndClear(ref hJob);
            }

            if (ResumeThread(hThread) == unchecked((uint)-1))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            CloseAndClear(ref hThread);

            using var stdoutStream = new MemoryStream();
            ptyDrain = StartDrainThread(ptyOutRead, null);
            errDrain = StartDrainThread(errRead, null);
            outDrain = StartDrainThread(outRead, stdoutStream);

            var deadline = Environment.TickCount64 + Math.Max(1, (long)timeout.TotalMilliseconds);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var remainingMs = deadline - Environment.TickCount64;
                if (remainingMs <= 0)
                {
                    TerminateJobOrProcess(ref hJob, hProcess);
                    throw new TimeoutException($"Command timed out after {timeout.TotalSeconds:0.#} s.");
                }

                uint slice = (uint)Math.Min(100, remainingMs);
                uint waitRes = WaitForSingleObject(hProcess, slice);
                if (waitRes == WAIT_OBJECT_0)
                {
                    break;
                }
            }

            GetExitCodeProcess(hProcess, out uint exitCode);

            // Terminate any lingering child processes before waiting on pipe EOF.
            CloseAndClear(ref hJob);
            if (hPc != IntPtr.Zero)
            {
                ClosePseudoConsole(hPc);
                hPc = IntPtr.Zero;
            }
            CloseAndClear(ref ptyInWrite);

            outDrain.Join(2000);
            ptyDrain.Join(500);
            errDrain.Join(500);

            var stdoutText = Encoding.UTF8.GetString(stdoutStream.ToArray());
            return new ConPtyResult(unchecked((int)exitCode), stdoutText);
        }
        catch (OperationCanceledException)
        {
            TerminateJobOrProcess(ref hJob, hProcess);
            throw;
        }
        finally
        {
            if (attrList != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(attrList);
                Marshal.FreeHGlobal(attrList);
            }

            // Close pseudo console, job, and write-side pipes BEFORE closing read-side pipes
            // so background drain threads observe clean EOF instead of invalid-handle exceptions.
            if (hPc != IntPtr.Zero)
            {
                ClosePseudoConsole(hPc);
                hPc = IntPtr.Zero;
            }

            CloseAndClear(ref hJob);
            CloseAndClear(ref hThread);
            CloseAndClear(ref hProcess);
            CloseAndClear(ref ptyInRead);
            CloseAndClear(ref ptyInWrite);
            CloseAndClear(ref ptyOutWrite);
            CloseAndClear(ref outWrite);
            CloseAndClear(ref errWrite);
            CloseAndClear(ref inRead);
            CloseAndClear(ref inWrite);

            outDrain?.Join(1000);
            ptyDrain?.Join(500);
            errDrain?.Join(500);

            CloseAndClear(ref ptyOutRead);
            CloseAndClear(ref outRead);
            CloseAndClear(ref errRead);
        }
    }

    private static Thread StartDrainThread(IntPtr pipeHandle, MemoryStream? sink)
    {
        var thread = new Thread(() =>
        {
            var buffer = new byte[4096];
            while (ReadFile(pipeHandle, buffer, (uint)buffer.Length, out uint bytesRead, IntPtr.Zero) && bytesRead > 0)
            {
                if (sink is not null)
                {
                    sink.Write(buffer, 0, (int)bytesRead);
                }
            }
        })
        {
            IsBackground = true,
            Name = "ConPtyPipeDrain",
        };
        thread.Start();
        return thread;
    }

    private static void TerminateJobOrProcess(ref IntPtr hJob, IntPtr hProcess)
    {
        if (hJob != IntPtr.Zero)
        {
            TerminateJobObject(hJob, 1);
            CloseAndClear(ref hJob);
        }
        else if (hProcess != IntPtr.Zero)
        {
            TerminateProcess(hProcess, 1);
        }
    }

    private static void CreatePipeOrThrow(out IntPtr readPipe, out IntPtr writePipe, IntPtr lpPipeAttributes)
    {
        if (!CreatePipe(out readPipe, out writePipe, lpPipeAttributes, 0))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    private static void CreatePipeWithSaOrThrow(out IntPtr readPipe, out IntPtr writePipe, ref SECURITY_ATTRIBUTES sa)
    {
        if (!CreatePipe(out readPipe, out writePipe, ref sa, 0))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    private static void CloseAndClear(ref IntPtr handle)
    {
        if (handle != IntPtr.Zero)
        {
            CloseHandle(handle);
            handle = IntPtr.Zero;
        }
    }

    private const int PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint STARTF_USESTDHANDLES = 0x00000100;
    private const uint STARTF_USESHOWWINDOW = 0x00000001;
    private const ushort SW_HIDE = 0;
    private const uint HANDLE_FLAG_INHERIT = 0x00000001;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    private const uint WAIT_OBJECT_0 = 0x00000000;

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct COORD(short x, short y)
    {
        public readonly short X = x;
        public readonly short Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEXW
    {
        public STARTUPINFOW StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, IntPtr lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(COORD size, IntPtr hInput, IntPtr hOutput, uint dwFlags, out IntPtr phPC);

    [DllImport("kernel32.dll")]
    private static extern void ClosePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, uint dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr lpAttributeList,
        uint dwFlags,
        IntPtr attribute,
        IntPtr lpValue,
        IntPtr cbSize,
        IntPtr lpPreviousValue,
        IntPtr lpReturnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int jobObjectInformationClass,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInformation,
        uint cbJobObjectInformationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        string lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOEXW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(IntPtr hFile, [Out] byte[] lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
