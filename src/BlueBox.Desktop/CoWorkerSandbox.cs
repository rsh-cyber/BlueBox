using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BlueBox.Desktop;

// Windows 10 1809+ x64 host. Only the per-step copy receives ACL entries for the disposable SID.
internal static class CoWorkerSandbox
{
    // WOW64 needs the system's AppContainer-readable HKLM\SOFTWARE\Microsoft\Wow64\x86 key.
    // Keep normal AppContainer system access, request no capabilities and never retry unsandboxed.
    internal const string IsolationMode = "appcontainer-zero-cap";
    private const int AttributeCount = 3; // security capabilities, job list and inherited pipe handles
    private const uint Suspended = 0x4, UnicodeEnvironment = 0x400, ExtendedStartup = 0x80000, NoWindow = 0x08000000;
    private const int HandleList = 0x20002, Capabilities = 0x20009, JobList = 0x2000D;
    private const uint KillOnClose = 0x2000, SingleProcess = 8, ProcessMemory = 0x100, JobMemory = 0x200;
    private const int TokenIsAppContainer = 29, TokenCapabilities = 30, TokenAppContainerSid = 31;

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityCapabilities
    {
        public nint Sid, Capabilities;
        public uint Count, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public ushort Show, ReservedLength;
        public nint ReservedBytes, Input, Output, Error, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint WorkingMin, WorkingMax;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
        public ulong Reads, Writes, Other, ReadBytes, WrittenBytes, OtherBytes;
        public nuint ProcessBytes, JobBytes, PeakProcessBytes, PeakJobBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Size;
        public nint Descriptor;
        public int Inherit;
    }

    private const string Kernel = "kernel32.dll";
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string name, out nint sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CreateAppContainerProfile(string name, string displayName, string description,
        nint capabilities, uint count, out nint sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DeleteAppContainerProfile(string name);
    [DllImport("advapi32.dll")] private static extern nint FreeSid(nint sid);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision, out nint descriptor, nint size);
    [DllImport(Kernel)] private static extern nint LocalFree(nint memory);
    [DllImport(Kernel, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectory(string path, ref SecurityAttributes attributes);
    [DllImport(Kernel, SetLastError = true)] private static extern SafeFileHandle CreateJobObjectW(nint security, nint name);
    [DllImport(Kernel, SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref JobLimits limits, int size);
    [DllImport(Kernel, SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref uint limits, int size);
    [DllImport(Kernel, SetLastError = true)]
    private static extern bool IsProcessInJob(SafeFileHandle process, SafeFileHandle job, out bool member);
    [DllImport(Kernel, SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);
    [DllImport(Kernel, SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint key, nint value, nuint size, nint previous, nint returned);
    [DllImport(Kernel)] private static extern void DeleteProcThreadAttributeList(nint attributes);
    [DllImport(Kernel, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder command, nint processAttributes, nint threadAttributes,
        bool inherit, uint flags, nint environment, string cwd, ref StartupInfoEx startup, out ProcessInfo info);
    [DllImport(Kernel, SetLastError = true)] private static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport(Kernel, SetLastError = true)] private static extern bool TerminateProcess(SafeFileHandle process, uint code);
    [DllImport(Kernel, SetLastError = true)] private static extern bool TerminateJobObject(SafeFileHandle job, uint code);
    [DllImport(Kernel, SetLastError = true)] private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint code);
    [DllImport(Kernel, SetLastError = true)] private static extern uint WaitForSingleObject(SafeFileHandle process, uint timeout);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeFileHandle process, uint access, out SafeFileHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeFileHandle token, int kind, nint data, int bytes, out int length);

    private static void Check(bool result, string operation)
    {
        if (!result) throw new Win32Exception(Marshal.GetLastWin32Error(), operation);
    }

    internal static void Register(string name, SecurityIdentifier expected)
    {
        int hr = CreateAppContainerProfile(name, name, "BlueBox isolated step", 0, 0, out nint sid);
        if (hr < 0) throw new Win32Exception(hr, "create-profile");
        try
        {
            if (!expected.Equals(new SecurityIdentifier(sid)))
            {
                Unregister(name);
                throw new InvalidDataException("unexpected-profile");
            }
        }
        finally { FreeSid(sid); }
    }

    internal static void Unregister(string name)
    {
        int result = DeleteAppContainerProfile(name);
        // A recovery retry may follow a completed deletion.
        if (result < 0 && result != unchecked((int)0x80070002) && result != unchecked((int)0x80070003))
            throw new Win32Exception(result, "delete-profile");
    }

    internal static SecurityIdentifier DeriveSid(string name)
    {
        Marshal.ThrowExceptionForHR(DeriveAppContainerSidFromAppContainerName(name, out nint sid));
        try { return new SecurityIdentifier(sid); }
        finally { FreeSid(sid); }
    }

    internal static void CreatePrivateDirectory(string path, SecurityIdentifier sid, bool writable)
    {
        using var user = WindowsIdentity.GetCurrent();
        string rights = writable ? "0x1201bf" : "GRGX"; // read/write without DELETE on the step root
        string label = writable ? "S:(ML;OICI;NW;;;LW)" : "";
        string acl = $"D:P(A;OICI;FA;;;{user.User!.Value})(A;OICI;{rights};;;{sid.Value}){label}";
        Check(ConvertStringSecurityDescriptorToSecurityDescriptor(acl, 1, out nint descriptor, 0), "directory-security");
        try
        {
            var attributes = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            Check(CreateDirectory(path, ref attributes), "private-directory");
        }
        finally { LocalFree(descriptor); }
    }

    private static void VerifyToken(SafeFileHandle process, SecurityIdentifier sid)
    {
        Check(OpenProcessToken(process, 8, out var token), "open-token");
        using (token)
        {
            nint buffer = Marshal.AllocHGlobal(4096);
            try
            {
                int Read(int kind)
                {
                    Check(GetTokenInformation(token, kind, buffer, 4096, out _), "token-" + kind);
                    return Marshal.ReadInt32(buffer);
                }
                if (Read(TokenIsAppContainer) != 1 || Read(TokenCapabilities) != 0)
                    throw new InvalidDataException("unexpected-capabilities");
                Read(TokenAppContainerSid);
                nint actualSid = Marshal.ReadIntPtr(buffer);
                if (actualSid == 0 || !sid.Equals(new SecurityIdentifier(actualSid)))
                    throw new InvalidDataException("unexpected-container");
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    // Attribute values must outlive CreateProcessW, including the SID referenced by SECURITY_CAPABILITIES.
    private sealed class Attributes : IDisposable
    {
        private readonly List<nint> values = [];
        internal nint List { get; }

        internal Attributes()
        {
            nuint size = 0;
            InitializeProcThreadAttributeList(0, AttributeCount, 0, ref size);
            nint list = Marshal.AllocHGlobal(checked((nint)size));
            if (!InitializeProcThreadAttributeList(list, AttributeCount, 0, ref size))
            {
                int error = Marshal.GetLastWin32Error();
                Marshal.FreeHGlobal(list);
                throw new Win32Exception(error, "startup-list");
            }
            List = list;
        }

        internal nint Allocate(int size)
        {
            nint memory = Marshal.AllocHGlobal(size);
            values.Add(memory);
            return memory;
        }

        internal void Add(int key, nint value, int size) =>
            Check(UpdateProcThreadAttribute(List, 0, (nuint)key, value, (nuint)size, 0, 0), "attribute-" + key);

        public void Dispose()
        {
            DeleteProcThreadAttributeList(List);
            Marshal.FreeHGlobal(List);
            foreach (nint value in values) Marshal.FreeHGlobal(value);
        }
    }

    internal sealed class Child : IDisposable
    {
        private readonly SafeFileHandle job = CreateJobObjectW(0, 0);
        private SafeFileHandle? process;
        internal int Id { get; private set; }

        internal void Start(string image, string cwd, SecurityIdentifier sid, long memory,
            AnonymousPipeServerStream input, AnonymousPipeServerStream output, CancellationToken token) =>
            Start(image, cwd, sid, memory, input, output, null, token);

        internal void Start(string image, string cwd, SecurityIdentifier sid, long memory,
            AnonymousPipeServerStream input, AnonymousPipeServerStream output, AnonymousPipeServerStream? error,
            CancellationToken token)
        {
            Check(!job.IsInvalid, "create-job");
            var limits = new JobLimits
            {
                Flags = KillOnClose | SingleProcess | ProcessMemory | JobMemory, ActiveProcesses = 1,
                ProcessBytes = checked((nuint)memory), JobBytes = checked((nuint)memory)
            };
            Check(SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<JobLimits>()), "job-limits");
            uint ui = 0xff;
            Check(SetInformationJobObject(job, 4, ref ui, sizeof(uint)), "job-ui");

            using var attributes = new Attributes();
            byte[] sidBytes = new byte[sid.BinaryLength];
            sid.GetBinaryForm(sidBytes, 0);
            nint sidData = attributes.Allocate(sidBytes.Length);
            Marshal.Copy(sidBytes, 0, sidData, sidBytes.Length);
            int size = Marshal.SizeOf<SecurityCapabilities>();
            nint caps = attributes.Allocate(size);
            Marshal.StructureToPtr(new SecurityCapabilities { Sid = sidData, Capabilities = 0, Count = 0 }, caps, false);
            attributes.Add(Capabilities, caps, size);

            // Attach the job during creation, so even loss of the host before ResumeThread is covered.
            nint jobs = attributes.Allocate(nint.Size);
            Marshal.WriteIntPtr(jobs, job.DangerousGetHandle());
            attributes.Add(JobList, jobs, nint.Size);
            var startup = new StartupInfoEx
            {
                Size = Marshal.SizeOf<StartupInfoEx>(), Flags = 0x100, Attributes = attributes.List,
                Input = input.ClientSafePipeHandle.DangerousGetHandle(),
                Output = output.ClientSafePipeHandle.DangerousGetHandle()
            };
            startup.Error = error?.ClientSafePipeHandle.DangerousGetHandle() ?? startup.Output;
            int handleCount = error == null ? 2 : 3;
            nint handles = attributes.Allocate(handleCount * nint.Size);
            Marshal.WriteIntPtr(handles, startup.Input);
            Marshal.WriteIntPtr(handles, nint.Size, startup.Output);
            if (error != null) Marshal.WriteIntPtr(handles, 2 * nint.Size, startup.Error);
            attributes.Add(HandleList, handles, handleCount * nint.Size);
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            // Windows expands the profile variables during AppContainer creation. Never inherit host paths.
            string environment = $"LOCALAPPDATA={cwd}\0SystemRoot={windows}\0TEMP={cwd}\0TMP={cwd}\0USERPROFILE={cwd}\0\0";
            nint env = attributes.Allocate(environment.Length * sizeof(char));
            Marshal.Copy(environment.ToCharArray(), 0, env, environment.Length);
            token.ThrowIfCancellationRequested();
            if (!File.Exists(image) || !Directory.Exists(cwd)) throw new InvalidDataException("missing-stage");
            Check(CreateProcessW(image, new StringBuilder($"\"{image}\""), 0, 0, true, Suspended | UnicodeEnvironment | ExtendedStartup | NoWindow,
                env, cwd, ref startup, out var info), "create-suspended");
            process = new SafeFileHandle(info.Process, true);
            using var thread = new SafeFileHandle(info.Thread, true);
            Id = info.ProcessId;
            input.DisposeLocalCopyOfClientHandle();
            output.DisposeLocalCopyOfClientHandle();
            error?.DisposeLocalCopyOfClientHandle();
            Check(IsProcessInJob(process, job, out bool member), "verify-job");
            if (!member) throw new InvalidDataException("unexpected-job");
            VerifyToken(process, sid);
            token.ThrowIfCancellationRequested();
            Check(ResumeThread(thread) == 1, "resume");
        }

        internal bool Exited(uint waitMs)
        {
            uint result = WaitForSingleObject(process!, waitMs);
            Check(result is 0 or 258, "wait");
            return result == 0;
        }

        internal uint ExitCode
        {
            get
            {
                Check(GetExitCodeProcess(process!, out uint code), "exit-code");
                return code;
            }
        }

        // The emulator's watchdog and all three pipe pumps can request termination.
        // Closing the job in Dispose remains the final fail-closed backstop.
        internal void Terminate()
        {
            if (!job.IsInvalid && !job.IsClosed) Check(TerminateJobObject(job, 1), "terminate-job");
        }

        public void Dispose()
        {
            try
            {
                if (process != null && !process.IsInvalid && !Exited(0))
                {
                    TerminateProcess(process, 1);
                    job.Dispose();
                    Check(Exited(5000), "terminate");
                }
            }
            finally
            {
                process?.Dispose();
                job.Dispose();
            }
        }
    }
}
