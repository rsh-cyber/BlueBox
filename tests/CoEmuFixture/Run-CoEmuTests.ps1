# SPDX-License-Identifier: GPL-2.0-only
[CmdletBinding()]
param([string]$OutputDir)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$repo=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if(!$OutputDir){$OutputDir=Join-Path $repo 'artifacts/co-emu'}
$bin=(Resolve-Path -LiteralPath $OutputDir).ProviderPath
$work=Join-Path $repo 'artifacts/co-emu'
$nonce=[Guid]::NewGuid().ToString('N')
$profile="BlueBox.CoEmu.Test.$nonce"
$step=Join-Path $work "test-$nonce"
$sample=Join-Path $step 'sample'
$oldTemp,$oldTmp=$env:TEMP,$env:TMP
$utf8=[Text.UTF8Encoding]::new($false,$true)
$registered=$false
$created=$false
$passed=0
$failed=0
$runs=0
$peak=[uint64]0
function Assert-Emu([bool]$condition,[string]$message) {if(!$condition){throw $message}}
function Test-Group([string]$name,[scriptblock]$body){
    try{& $body;$script:passed++;Write-Host "PASS $name"}
    catch{$script:failed++;Write-Host "FAIL $name -- $($_.Exception.Message) line $($_.InvocationInfo.ScriptLineNumber)"}
}
function Call([string]$name,[object[]]$argsList=@(),[string]$convention='cdecl',[object]$thisArg=$null,[switch]$Crt){
    $map=if($Crt){$rvas.crt}else{$rvas.static}
    $result=@{entryRva=[uint32]$map.$name;callingConvention=$convention;args=@($argsList)}
    if($null -ne $thisArg){$result.thisArg=$thisArg}
    return $result
}
function Const([uint32]$value){return @{kind='const';value=$value}}
function Ptr([string]$kind,[uint32]$offset=0){return @{kind=$kind;offset=$offset}}
function Rva([uint32]$rva){return @{kind='image-rva';rva=$rva}}
function InputPtr([string]$id='a'){return @{kind='input-ptr';id=$id}}
function Readback([string]$kind,[uint32]$length){return @{kind=$kind;length=$length}}
function Request([object[]]$calls,[hashtable]$options=@{},[switch]$Crt){
    $target=if($Crt){'CoEmuFixtureCrt.x86.dll'}else{'CoEmuFixture.x86.dll'}
    $req=@{
        sampleRoot=$sample;targetPe=$target
        limits=@{maxInstructions=5000000;maxMemOps=20000000;timeoutMs=3000}
        calls=@($calls)
    }
    foreach($key in $options.Keys){$req[$key]=$options[$key]}
    return $req
}
function Invoke-Emu($request,[string]$raw=''){
    if(!$raw){$raw=$request|ConvertTo-Json -Compress -Depth 24}
    $wire=$utf8.GetBytes($raw+[char]10)
    $run=[CoEmuSandbox]::Run("$sample/BlueBox.CoEmu.exe",$sample,$sid,$wire)
    $script:runs++
    $script:peak=[Math]::Max($script:peak,[uint64]$run.Peak)
    Assert-Emu ($run.Capabilities -eq 0 -and $run.AppContainer -and $run.InJob -and $run.ProcessLimit -eq 1 -and
        $run.ProcessMemory -eq 256MB -and $run.JobMemory -eq 256MB -and $run.KillOnClose) 'sandbox token/job mismatch'
    Assert-Emu (!$run.Error -and $run.Output.EndsWith([string][char]10) -and
        $run.Output.TrimEnd([char]10).IndexOf([char]10) -lt 0 -and $utf8.GetByteCount($run.Output) -le 256KB) 'wire output invalid'
    Assert-Emu ($run.Output -notmatch '[A-Za-z]:[\\/]|\\Device\\|\\Users\\' -and
        $run.Output -notmatch [regex]::Escape([Environment]::UserName) -and
        $run.Output -notmatch [regex]::Escape($sample)) 'host data leaked'
    $data=ConvertFrom-Json -InputObject $run.Output
    Assert-Emu ($data.stopDetail.Length -le 256 -and $data.stopDetail -notmatch '[\\/\x00-\x1f\x7f-\xff]') 'unsafe stopDetail'
    return [pscustomobject]@{Data=$data;Exit=$run.ExitCode;Raw=$run.Output;Peak=$run.Peak}
}
function Ok($run) {
    Assert-Emu ($run.Exit -eq 0 -and $run.Data.ok -and $run.Data.code -eq 'ok' -and $run.Data.stopReason -eq 'returned' -and
        @($run.Data.calls|Where-Object stopReason -ne returned).Count -eq 0) "expected returned; got $($run.Data.code) rc=$($run.Exit)"
}
function Denied($run,[string[]]$reason) {
    Assert-Emu ($run.Exit -eq 3 -and !$run.Data.ok -and $run.Data.code -in $reason -and
         $run.Data.stopReason -eq $run.Data.code -and @($run.Data.readbacks).Count -eq 0) "expected $($reason -join '|'); got $($run.Data.code)"
}
function Hex([byte[]]$bytes){return [BitConverter]::ToString($bytes).Replace('-','').ToLowerInvariant()}
function Sha([byte[]]$bytes){
    $hash=[Security.Cryptography.SHA256]::Create()
    try{return Hex ($hash.ComputeHash($bytes))}finally{$hash.Dispose()}
}
function Check-Readback($rb,[byte[]]$expected){
    Assert-Emu ($rb.length -eq $expected.Length -and $rb.hex -ceq (Hex $expected) -and $rb.sha256 -ceq (Sha $expected)) 'readback byte/hash mismatch'
}
try{
    Assert-Emu (@(Get-Process -Name 'BlueBox.CoEmu' -ErrorAction SilentlyContinue).Count -eq 0) 'existing CoEmu process'
    Assert-Emu ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($step)).DriveFormat -eq 'NTFS') 'NTFS required'
    Assert-Emu (!(Test-Path -LiteralPath $step)) 'test directory collision'
    [void][IO.Directory]::CreateDirectory($step)
    $created=$true
    $env:TEMP=$env:TMP=$step
    if(!('CoEmuSandbox' -as [type])){
        Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

public sealed class CoEmuRun {
    public string Output, Error;
    public int ExitCode, Capabilities;
    public bool AppContainer, SidMatches, InJob, KillOnClose;
    public uint ProcessLimit;
    public ulong ProcessMemory, JobMemory, Peak;
}
public static class CoEmuSandbox {
    [StructLayout(LayoutKind.Sequential)] struct SecurityAttributes {public int Length;public IntPtr Descriptor;[MarshalAs(UnmanagedType.Bool)] public bool Inherit;}
    [StructLayout(LayoutKind.Sequential)] struct SecurityCapabilities {public IntPtr Sid, Capabilities;public uint Count, Reserved;}
    [StructLayout(LayoutKind.Sequential)] struct Startup {
        public uint Size;public IntPtr Reserved, Desktop, Title;
        public uint X,Y,XSize,YSize,XCountChars,YCountChars,Fill,Flags;
        public ushort Show,Reserved2Size;public IntPtr Reserved2,Input,Output,Error;
    }
    [StructLayout(LayoutKind.Sequential)] struct StartupEx {public Startup Info;public IntPtr Attributes;}
    [StructLayout(LayoutKind.Sequential)] struct ProcessInfo {public IntPtr Process,Thread;public uint Pid,Tid;}
    [StructLayout(LayoutKind.Sequential)] struct BasicLimit {
        public long PerProcessTime,PerJobTime;public uint Flags;public UIntPtr Minimum,Maximum;
        public uint ActiveLimit;public UIntPtr Affinity;public uint Priority,Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)] struct IoCounters {public ulong ReadOps,WriteOps,OtherOps,ReadBytes,WriteBytes,OtherBytes;}
    [StructLayout(LayoutKind.Sequential)] struct ExtendedLimit {
        public BasicLimit Basic;public IoCounters Io;public UIntPtr ProcessMemory,JobMemory,PeakProcess,PeakJob;
    }
    [DllImport("userenv.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] static extern int CreateAppContainerProfile(string name,string display,string description,IntPtr caps,uint count,out IntPtr sid);
    [DllImport("userenv.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] public static extern int DeleteAppContainerProfile(string name);
    [DllImport("advapi32.dll")] static extern IntPtr FreeSid(IntPtr sid);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool CreatePipe(out IntPtr read,out IntPtr write,ref SecurityAttributes attrs,uint size);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool SetHandleInformation(IntPtr handle,uint mask,uint flags);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool InitializeProcThreadAttributeList(IntPtr list,int count,int flags,ref UIntPtr bytes);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool UpdateProcThreadAttribute(IntPtr list,uint flags,UIntPtr attribute,IntPtr value,UIntPtr size,IntPtr previous,IntPtr returned);
    [DllImport("kernel32.dll")] static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool CreateProcessW(string app,StringBuilder cmd,IntPtr pa,IntPtr ta,bool inherit,uint flags,IntPtr env,string cwd,ref StartupEx si,out ProcessInfo pi);
    [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode)] static extern IntPtr CreateJobObjectW(IntPtr attrs,string name);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool SetInformationJobObject(IntPtr job,int kind,ref ExtendedLimit limits,uint size);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool QueryInformationJobObject(IntPtr job,int kind,out ExtendedLimit limits,uint size,out uint returned);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool AssignProcessToJobObject(IntPtr job,IntPtr process);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool IsProcessInJob(IntPtr process,IntPtr job,out bool result);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool TerminateJobObject(IntPtr job,uint code);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool TerminateProcess(IntPtr process,uint code);
    [DllImport("kernel32.dll",SetLastError=true)] static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll",SetLastError=true)] static extern uint WaitForSingleObject(IntPtr handle,uint ms);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool GetExitCodeProcess(IntPtr process,out uint code);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool OpenProcessToken(IntPtr process,uint access,out IntPtr token);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool GetTokenInformation(IntPtr token,int type,IntPtr info,uint len,out uint returned);
    static void Check(bool success,string operation) {if(!success)throw new Win32Exception(Marshal.GetLastWin32Error(),operation+" (Win32 "+Marshal.GetLastWin32Error()+")");}
    static void Close(ref IntPtr h) {if(h!=IntPtr.Zero){CloseHandle(h);h=IntPtr.Zero;}}
    static void Free(ref IntPtr p){if(p!=IntPtr.Zero){Marshal.FreeHGlobal(p);p=IntPtr.Zero;}}
    static void Pipe(out IntPtr parent,out IntPtr child,bool childReads){
        var sa=new SecurityAttributes{Length=Marshal.SizeOf(typeof(SecurityAttributes)),Inherit=true};
        IntPtr read,write;Check(CreatePipe(out read,out write,ref sa,0),"CreatePipe");
        parent=childReads?write:read;child=childReads?read:write;
        Check(SetHandleInformation(parent,1,0),"SetHandleInformation");
    }
    static int TokenInt(IntPtr token,int type) {
        uint len;GetTokenInformation(token,type,IntPtr.Zero,0,out len);
        Check(len>=4,"Token information size");
        IntPtr p=Marshal.AllocHGlobal((int)len);
        try {Check(GetTokenInformation(token,type,p,len,out len),"GetTokenInformation");return Marshal.ReadInt32(p);}
        finally {Marshal.FreeHGlobal(p);}
    }
    static bool TokenSidMatches(IntPtr token, SecurityIdentifier expected) {
        uint len;GetTokenInformation(token,31,IntPtr.Zero,0,out len);
        Check(len>=(uint)IntPtr.Size,"Token AppContainer SID size");
        IntPtr p=Marshal.AllocHGlobal((int)len);
        try {
            Check(GetTokenInformation(token,31,p,len,out len),"GetTokenInformation(AppContainerSid)");
            IntPtr actual=Marshal.ReadIntPtr(p);
            return actual!=IntPtr.Zero && expected.Equals(new SecurityIdentifier(actual));
        } finally {Marshal.FreeHGlobal(p);}
    }
    public static SecurityIdentifier Create(string name) {
        IntPtr p;Marshal.ThrowExceptionForHR(CreateAppContainerProfile(name,name,name,IntPtr.Zero,0,out p));
        try{return new SecurityIdentifier(p);}finally{FreeSid(p);}
    }
    static FileStream Stream(ref IntPtr p,FileAccess access) {
        var safe=new SafeFileHandle(p,true);p=IntPtr.Zero;
        try{return new FileStream(safe,access,4096,false);}catch{safe.Dispose();throw;}
    }
    static string Drain(FileStream stream,int limit) {
        using(stream)using(var output=new MemoryStream()) {
            var buffer=new byte[8192];int n;
            while((n=stream.Read(buffer,0,buffer.Length))>0) {
                if(output.Length+n>limit)throw new InvalidDataException("output limit");
                output.Write(buffer,0,n);
            }
            return new UTF8Encoding(false,true).GetString(output.ToArray());
        }
    }
    public static CoEmuRun Run(string exe,string cwd,SecurityIdentifier sid,byte[] wire) {
        IntPtr parentIn=IntPtr.Zero,childIn=IntPtr.Zero,parentOut=IntPtr.Zero,childOut=IntPtr.Zero,parentErr=IntPtr.Zero,childErr=IntPtr.Zero;
        IntPtr job=IntPtr.Zero,token=IntPtr.Zero,attrs=IntPtr.Zero,cap=IntPtr.Zero,psid=IntPtr.Zero,handles=IntPtr.Zero,env=IntPtr.Zero;
        bool attrsReady=false,assigned=false;
        ProcessInfo pi=new ProcessInfo();
        try {
            Pipe(out parentIn,out childIn,true);Pipe(out parentOut,out childOut,false);Pipe(out parentErr,out childErr,false);
            byte[] sidBytes=new byte[sid.BinaryLength];sid.GetBinaryForm(sidBytes,0);
            psid=Marshal.AllocHGlobal(sidBytes.Length);Marshal.Copy(sidBytes,0,psid,sidBytes.Length);
            var sc=new SecurityCapabilities{Sid=psid};
            cap=Marshal.AllocHGlobal(Marshal.SizeOf(typeof(SecurityCapabilities)));Marshal.StructureToPtr(sc,cap,false);
            handles=Marshal.AllocHGlobal(IntPtr.Size*3);Marshal.WriteIntPtr(handles,0,childIn);Marshal.WriteIntPtr(handles,IntPtr.Size,childOut);Marshal.WriteIntPtr(handles,2*IntPtr.Size,childErr);
            UIntPtr bytes=UIntPtr.Zero;InitializeProcThreadAttributeList(IntPtr.Zero,2,0,ref bytes);
            attrs=Marshal.AllocHGlobal(checked((int)bytes.ToUInt64()));
            Check(InitializeProcThreadAttributeList(attrs,2,0,ref bytes),"InitializeProcThreadAttributeList");attrsReady=true;
            Check(UpdateProcThreadAttribute(attrs,0,(UIntPtr)0x20009,cap,(UIntPtr)Marshal.SizeOf(typeof(SecurityCapabilities)),IntPtr.Zero,IntPtr.Zero),"SECURITY_CAPABILITIES");
            Check(UpdateProcThreadAttribute(attrs,0,(UIntPtr)0x20002,handles,(UIntPtr)(IntPtr.Size*3),IntPtr.Zero,IntPtr.Zero),"HANDLE_LIST");
            job=CreateJobObjectW(IntPtr.Zero,null);Check(job!=IntPtr.Zero,"CreateJobObject");
            var limit=new ExtendedLimit();limit.Basic.Flags=0x2000|0x8|0x100|0x200;limit.Basic.ActiveLimit=1;
            limit.ProcessMemory=limit.JobMemory=(UIntPtr)(256u<<20);
            uint limitSize=(uint)Marshal.SizeOf(typeof(ExtendedLimit));
            Check(SetInformationJobObject(job,9,ref limit,limitSize),"SetInformationJobObject");
            var start=new StartupEx();start.Info.Size=(uint)Marshal.SizeOf(typeof(StartupEx));start.Info.Flags=0x100;
            start.Info.Input=childIn;start.Info.Output=childOut;start.Info.Error=childErr;start.Attributes=attrs;
            string windows=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            env=Marshal.StringToHGlobalUni("APPDATA="+cwd+"\0LOCALAPPDATA="+cwd+"\0PATH="+windows+"\\System32;"+windows+"\0SystemDrive="+windows.Substring(0,2)+"\0SystemRoot="+windows+"\0TEMP="+cwd+"\0TMP="+cwd+"\0USERPROFILE="+cwd+"\0WINDIR="+windows+"\0\0");
            Check(CreateProcessW(exe,new StringBuilder("\""+exe+"\""),IntPtr.Zero,IntPtr.Zero,true,0x08080404,env,cwd,ref start,out pi),"CreateProcessW");
            Close(ref childIn);Close(ref childOut);Close(ref childErr);
            Check(AssignProcessToJobObject(job,pi.Process),"AssignProcessToJobObject");assigned=true;
            bool inJob;Check(IsProcessInJob(pi.Process,job,out inJob),"IsProcessInJob");
            Check(OpenProcessToken(pi.Process,8,out token),"OpenProcessToken");
            var result=new CoEmuRun{AppContainer=TokenInt(token,29)==1,Capabilities=TokenInt(token,30),SidMatches=TokenSidMatches(token,sid),InJob=inJob};
            uint returned;Check(QueryInformationJobObject(job,9,out limit,limitSize,out returned),"QueryInformationJobObject");
            result.ProcessLimit=limit.Basic.ActiveLimit;result.ProcessMemory=limit.ProcessMemory.ToUInt64();result.JobMemory=limit.JobMemory.ToUInt64();
            result.KillOnClose=(limit.Basic.Flags&0x2000)!=0;
            if(!result.AppContainer||result.Capabilities!=0||!result.SidMatches||!inJob||result.ProcessLimit!=1||result.ProcessMemory!=268435456||result.JobMemory!=268435456||!result.KillOnClose)
                throw new InvalidOperationException("sandbox verification failed");
            var stdin=Stream(ref parentIn,FileAccess.Write);
            var stdout=Stream(ref parentOut,FileAccess.Read);
            var stderr=Stream(ref parentErr,FileAccess.Read);
            var outTask=Task.Run(()=>Drain(stdout,256*1024));
            var errTask=Task.Run(()=>Drain(stderr,4096));
            Check(ResumeThread(pi.Thread)!=UInt32.MaxValue,"ResumeThread");
            var writeTask=Task.Run(()=>{using(stdin){try{stdin.Write(wire,0,wire.Length);}catch(IOException){/* invalid requests may close the pipe early */}}});
            Check(WaitForSingleObject(pi.Process,15000)==0,"emulator host deadline");
            if(!Task.WaitAll(new Task[]{writeTask,outTask,errTask},5000))throw new TimeoutException("pipe drain");
            uint rc;Check(GetExitCodeProcess(pi.Process,out rc),"GetExitCodeProcess");
            Check(QueryInformationJobObject(job,9,out limit,limitSize,out returned),"peak memory");
            result.ExitCode=unchecked((int)rc);result.Output=outTask.Result;result.Error=errTask.Result;result.Peak=limit.PeakJob.ToUInt64();
            return result;
        } finally {
            if(pi.Process!=IntPtr.Zero&&WaitForSingleObject(pi.Process,0)!=0) {
                if(assigned)TerminateJobObject(job,99);else TerminateProcess(pi.Process,99);
                WaitForSingleObject(pi.Process,5000);
            }
            Close(ref pi.Thread);Close(ref pi.Process);Close(ref job);Close(ref token);
            Close(ref parentIn);Close(ref childIn);Close(ref parentOut);Close(ref childOut);Close(ref parentErr);Close(ref childErr);
            if(attrsReady)DeleteProcThreadAttributeList(attrs);
            Free(ref attrs);Free(ref cap);Free(ref handles);Free(ref psid);Free(ref env);
        }
    }
}
'@
    }
    $sid=[CoEmuSandbox]::Create($profile)
    $registered=$true
    # Only the disposable test staging directory receives AppContainer ReadAndExecute;
    # zero host parent directories are ever mutated.
    $identity=[Security.Principal.WindowsIdentity]::GetCurrent()
    $acl=[Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true,$false)
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($identity.User,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
    Set-Acl -LiteralPath $step -AclObject $acl
    [void][IO.Directory]::CreateDirectory($sample)
    Copy-Item -LiteralPath "$bin/BlueBox.CoEmu.exe" -Destination $sample
    foreach($dll in 'CoEmuFixture.x86.dll','CoEmuFixtureCrt.x86.dll'){Copy-Item -LiteralPath "$bin/fixtures/$dll" -Destination $sample}
    $rvas=Get-Content -Raw -LiteralPath "$bin/fixtures/fixtures-rvas.json"|ConvertFrom-Json
    $receipt=Get-Content -Raw -LiteralPath "$bin/source.json"|ConvertFrom-Json
    $exeHash=(Get-FileHash -LiteralPath "$sample/BlueBox.CoEmu.exe").Hash
    $staticHash=(Get-FileHash -LiteralPath "$sample/CoEmuFixture.x86.dll").Hash
    $crtHash=(Get-FileHash -LiteralPath "$sample/CoEmuFixtureCrt.x86.dll").Hash

    Test-Group 'receipt and nine license files' {
        Assert-Emu ($receipt.binarySha256 -eq $exeHash -and $receipt.machine -eq 'x64' -and $receipt.license -eq 'GPL-2.0-only' -and
            $receipt.unicornVersion -eq '2.1.4' -and $receipt.bytes -eq (Get-Item -LiteralPath "$sample/BlueBox.CoEmu.exe").Length -and
            @($receipt.dependencies).Count -eq 1 -and $receipt.dependencies[0] -eq 'kernel32.dll') 'source receipt mismatch'
        $expectedLicenses=@('LICENSE','COPYING','COPYING.LGPL2','COPYING_GLIB','COPYING.LIB','QEMU-LICENSE','AUTHORS.TXT','CREDITS.TXT','THIRD_PARTY_NOTICES.txt')
        foreach($name in $expectedLicenses){
            Assert-Emu ((Get-Item -LiteralPath "$bin/licenses/$name").Length -gt 0) "missing $name"
        }
        Assert-Emu ((Get-FileHash -LiteralPath "$bin/licenses/LICENSE").Hash -eq (Get-FileHash -LiteralPath "$bin/licenses/COPYING").Hash -and
            (Get-FileHash -LiteralPath "$bin/licenses/THIRD_PARTY_NOTICES.txt").Hash -eq (Get-FileHash -LiteralPath "$repo/src/BlueBox.CoEmu/THIRD_PARTY_NOTICES.txt").Hash) 'license hash mismatch'
        $upstream='D:\gal解包\04_工具\co-emu-toolchain\unicorn-2.1.4'
        if(Test-Path -LiteralPath "$upstream/COPYING"){
            Assert-Emu ((Get-FileHash -LiteralPath "$bin/licenses/QEMU-LICENSE").Hash -eq (Get-FileHash -LiteralPath "$upstream/qemu/LICENSE").Hash -and
                (Get-FileHash -LiteralPath "$bin/licenses/CREDITS.TXT").Hash -eq (Get-FileHash -LiteralPath "$upstream/CREDITS.TXT").Hash) 'upstream qemu/credits hash mismatch'
        }
    }
    Test-Group 'cdecl stdcall multi-executable-section' {
        $req=Request @((Call AddCdecl @((Const 3),(Const 5))),(Call AddStdcall @((Const 20),(Const 22)) 'stdcall'),(Call OtherSection))
        $run=Invoke-Emu $req;Ok $run
        Assert-Emu (($run.Data.calls.eax -join ',') -eq '8,42,123') 'arithmetic mismatch'
    }
    Test-Group 'thiscall ordered persistent image and input-initialized output' {
        $this=Rva $rvas.static.g_engine
        $req=Request @((Call InitSbox @((Const 7)) 'thiscall' $this),(Call Decode @((Ptr 'output-ptr'),@{kind='output-len'}) 'thiscall' $this)) @{
            inputs=@(@{id='a';kind='hex';hex='01020304'});output=@{size=4;initFromInput='a'}
            memoryWrites=@(@{rva=$rvas.static.g_engine;hex='05000000'})
            readbacks=@((Readback output 4),@{kind='image-rva';rva=$rvas.static.g_sbox;length=4})
        }
        $run=Invoke-Emu $req;Ok $run
        Assert-Emu (($run.Data.calls.eax -join ',') -eq '256,4') 'thiscall returns'
        Check-Readback $run.Data.readbacks[0] ([byte[]]@(16,16,16,16))
        Check-Readback $run.Data.readbacks[1] ([byte[]]@(12,13,14,15))
    }
    Test-Group 'MMX x87 and GS' {
        $req=Request @((Call MixedMath @((Ptr 'output-ptr'))),(Call StackCookie @((Const 9))),(Call BssRead)) @{
            output=@{size=12};readbacks=@((Readback output 12))
        }
        $run=Invoke-Emu $req;Ok $run
        Assert-Emu ($run.Data.calls[1].eax -eq 19 -and $run.Data.calls[2].eax -eq 0) 'GS/BSS return'
        Check-Readback $run.Data.readbacks[0] ([byte[]]@(13,0,0,0,4,0,0,0,34,0,0,0))
    }
    Test-Group 'SHA-256 boundary lengths and input file slice' {
        # Empty and abc are also checked at startup of every process.
        foreach($n in 3,55,56,64,32768){
            $data=[byte[]]::new($n)
            for($i=0;$i -lt $n;$i++){$data[$i]=[byte]($i%251)}
            if($n -eq 3){$data=[Text.Encoding]::ASCII.GetBytes('abc')}
            [IO.File]::WriteAllBytes("$sample/payload.bin",$data)
            $req=Request @((Call BssRead)) @{inputs=@(@{id='a';kind='file-slice';relPath='payload.bin';offset=0;length=$n})
                readbacks=@(@{kind='input';id='a';length=$n})}
            $run=Invoke-Emu $req;Ok $run;Check-Readback $run.Data.readbacks[0] $data
        }
    }
    Test-Group 'two 64 KiB hex inputs and empty hex' {
        $req=Request @((Call AddCdecl @(@{kind='input-len';id='a'},@{kind='input-len';id='b'}))) @{
            inputs=@(@{id='a';kind='hex';hex=('ab'*65536)},@{id='b';kind='hex';hex=('00'*65536)})
            output=@{size=0;initHex=''};scratch=@{size=0;initHex=''}
        }
        $run=Invoke-Emu $req;Ok $run;Assert-Emu ($run.Data.calls[0].eax -eq 131072) 'large request'
        $req.inputs[0].hex='';$run=Invoke-Emu $req;Ok $run;Assert-Emu ($run.Data.calls[0].eax -eq 65536) 'empty hex'
    }
    Test-Group 'deterministic CPUID RDTSC RDTSCP' {
        $req=Request @((Call Determinism @((Ptr 'output-ptr')))) @{output=@{size=36};readbacks=@((Readback output 36))}
        $one=Invoke-Emu $req;Ok $one;$two=Invoke-Emu $req;Ok $two
        $a=$one.Raw -replace '"elapsedMs":\d+','"elapsedMs":0';$b=$two.Raw -replace '"elapsedMs":\d+','"elapsedMs":0'
        Assert-Emu ($a -ceq $b) 'non-deterministic response'
        $h=$one.Data.readbacks[0].hex
        Assert-Emu ($h.Substring(0,32) -eq '0100000047656e756e74656c696e6549' -and $h.Substring(64,8) -eq '00000000') 'CPUID or auxiliary mismatch'
        $t1=[Convert]::ToUInt32(($h.Substring(38,2)+$h.Substring(36,2)+$h.Substring(34,2)+$h.Substring(32,2)),16)
        $t2=[Convert]::ToUInt32(($h.Substring(54,2)+$h.Substring(52,2)+$h.Substring(50,2)+$h.Substring(48,2)),16)
        Assert-Emu ($t1 -gt 0 -and $t2 -gt $t1) 'TSC nonmonotonic'
    }
    Test-Group 'REP memory limit and global budgets' {
        $req=Request @((Call RepBomb @((Ptr 'output-ptr'),(InputPtr)))) @{
            inputs=@(@{id='a';kind='hex';hex=('00'*65536)});output=@{size=65536}
            limits=@{maxInstructions=5000000;maxMemOps=300;timeoutMs=3000}}
        Denied (Invoke-Emu $req) 'mem-op-limit'
        $req=Request @((Call BssRead),(Call BssRead),(Call BssRead)) @{limits=@{maxInstructions=3;maxMemOps=20000000;timeoutMs=3000}}
        Denied (Invoke-Emu $req) 'insn-limit'
        $req=Request @((Call Spin)) @{limits=@{maxInstructions=5000000;maxMemOps=20000000;timeoutMs=50}}
        Denied (Invoke-Emu $req) 'timeout'
    }
    Test-Group 'unapproved import stops remaining calls and readbacks' {
        $req=Request @((Call Tick),(Call BssRead)) @{output=@{size=1};readbacks=@((Readback output 1))}
        $run=Invoke-Emu $req;Denied $run 'import-hit'
        Assert-Emu (@($run.Data.calls).Count -eq 1 -and $run.Data.stopDetail -eq 'kernel32.dll!GetTickCount') 'executed later call or missing import detail'
    }
    Test-Group 'W^X for guest writes and memoryWrites' {
        Denied (Invoke-Emu (Request @((Call WriteByte @((Rva $rvas.static.AddCdecl)))))) 'wx-violation'
        Denied (Invoke-Emu (Request @((Call BssRead)) @{memoryWrites=@(@{rva=$rvas.static.AddCdecl;hex='90'})})) 'wx-violation'
        Denied (Invoke-Emu (Request @((Call WriteByte @((InputPtr)))) @{inputs=@(@{kind='hex';id='a';hex='00'})})) 'wx-violation'
    }
    Test-Group 'guard page and stack imbalance' {
        Denied (Invoke-Emu (Request @((Call Guard)))) 'unmapped-write'
        Denied (Invoke-Emu (Request @((Call AddStdcall @((Const 1),(Const 2)) 'cdecl')))) 'stack-imbalance'
    }
    Test-Group 'software interrupts illegal instructions and hardware ports' {
        foreach($pair in @(@('Int2e','int-denied'),@('Invalid','cpu-fault'),@('Cli','privileged-insn'),@('Hlt','privileged-insn'),@('PortIn','privileged-insn'),@('PortOut','privileged-insn'),@('Sysenter','syscall-denied'),@('Syscall','syscall-denied'))){
            Denied (Invoke-Emu (Request @((Call $pair[0])))) $pair[1]
        }
    }
    Test-Group 'CRT memory sequence including calloc memmove memcmp' {
        $req=Request @((Call MemorySequence @((Ptr 'output-ptr'),(InputPtr)) -Crt)) @{
            allowMemoryCrt=$true;inputs=@(@{id='a';kind='hex';hex='0102030405060708'})
            output=@{size=16};readbacks=@((Readback output 16))
        } -Crt
        $run=Invoke-Emu $req;Ok $run;Assert-Emu ($run.Data.calls[0].eax -eq 1) 'CRT result'
        Check-Readback $run.Data.readbacks[0] ([byte[]]@(1,2,1,2,3,4,5,6,90,90,90,90,90,90,90,90))
        $req.allowMemoryCrt=$false;Denied (Invoke-Emu $req) 'import-hit'
    }
    Test-Group 'CRT W^X and invalid free' {
        Denied (Invoke-Emu (Request @((Call CopyTo @((Rva $rvas.crt.CopyTo),(InputPtr)) -Crt)) @{
            allowMemoryCrt=$true;inputs=@(@{id='a';kind='hex';hex='00000000'})
        } -Crt)) 'wx-violation'
        Denied (Invoke-Emu (Request @((Call SetTo @((Rva $rvas.crt.CopyTo)) -Crt)) @{allowMemoryCrt=$true} -Crt)) 'wx-violation'
        foreach($name in 'DoubleFree','InteriorFree'){
            Denied (Invoke-Emu (Request @((Call $name -Crt)) @{allowMemoryCrt=$true} -Crt)) 'heap-invalid-free'
        }
    }
    Test-Group 'strict JSON malformed duplicate unknown depth control and size' {
        $req=Request @((Call BssRead))
        $raw=$req|ConvertTo-Json -Compress -Depth 24
        foreach($bad in @('{','[]',($raw.TrimEnd('}')+',"targetPe":"x"}'),($raw.TrimEnd('}')+',"extra":true}'),
            ($raw.TrimEnd('}')+',"extra":'+('['*13)+'0'+(']'*13)+'}'),($raw.Replace('3000','03000')),($raw.Replace('3000','-1')),
            ($raw.Replace('3000','1e2')),($raw.Replace('3000','18446744073709551616')),($raw.Replace('.dll','\u0000.dll')),
            ($raw.Replace('.dll','\u0080.dll')),($raw.Replace('.dll','\ud800.dll')),(' '* (560KB+1)+$raw))){
            Denied (Invoke-Emu $null $bad) 'invalid-request'
        }
    }
    Test-Group 'path confinement absolute path and reparse/hardlink' {
        $req=Request @((Call BssRead))
        $req.targetPe="$sample\CoEmuFixture.x86.dll";Ok (Invoke-Emu $req)
        foreach($p in '..\CoEmuFixture.x86.dll','C:\Windows\System32\kernel32.dll','CoEmuFixture.x86.dll:stream','.\CoEmuFixture.x86.dll'){
            $req.targetPe=$p;Denied (Invoke-Emu $req) 'invalid-path'
            $sliceReq=Request @((Call BssRead)) @{inputs=@(@{id='a';kind='file-slice';relPath=$p;offset=0;length=4})}
            Denied (Invoke-Emu $sliceReq) 'invalid-path'
        }
        $link=Join-Path $sample 'junction'
        try{
            [void](New-Item -ItemType Junction -Path $link -Target $sample)
            $req.targetPe='junction\CoEmuFixture.x86.dll';Denied (Invoke-Emu $req) @('unsafe-path','path-open-failed')
            $sliceReq=Request @((Call BssRead)) @{inputs=@(@{id='a';kind='file-slice';relPath='junction\CoEmuFixture.x86.dll';offset=0;length=4})}
            Denied (Invoke-Emu $sliceReq) @('unsafe-path','path-open-failed')
        }finally{if(Test-Path -LiteralPath $link){[IO.Directory]::Delete($link)}}
        $hard=Join-Path $sample 'hard.dll'
        try{
            [void](New-Item -ItemType HardLink -Path $hard -Target "$sample\CoEmuFixture.x86.dll")
            $req.targetPe='hard.dll';Denied (Invoke-Emu $req) 'unsafe-path'
            $sliceReq=Request @((Call BssRead)) @{inputs=@(@{id='a';kind='file-slice';relPath='hard.dll';offset=0;length=4})}
            Denied (Invoke-Emu $sliceReq) 'unsafe-path'
        }finally{if(Test-Path -LiteralPath $hard){Remove-Item -LiteralPath $hard -Force}}
    }
    Test-Group 'malformed PE, PE64, IAT target, RWX merged page and entry/readback bounds' {
        $bytes=[IO.File]::ReadAllBytes("$sample/CoEmuFixture.x86.dll")
        $bad=Join-Path $sample 'bad.dll'
        [IO.File]::WriteAllBytes($bad,[byte[]]@(0x4d,0x5a))
        $req=Request @((Call BssRead)) @{targetPe='bad.dll'}
        Denied (Invoke-Emu $req) 'invalid-pe'
        Denied (Invoke-Emu (Request @((Call BssRead)) @{targetPe='BlueBox.CoEmu.exe'})) 'invalid-pe'
        # Patch import descriptor FirstThunk to point to .text, PE header, and unaligned RVA
        $pe=[BitConverter]::ToInt32($bytes,0x3c)
        $importDirRva=[BitConverter]::ToUInt32($bytes,$pe+24+96+8)
        $numSec=[BitConverter]::ToUInt16($bytes,$pe+6)
        $secOff=$pe+24+[BitConverter]::ToUInt16($bytes,$pe+20)
        $importFileOff=$null
        for($si=0;$si -lt $numSec;$si++){
            $o=$secOff+$si*40
            $va=[BitConverter]::ToUInt32($bytes,$o+12);$vs=[BitConverter]::ToUInt32($bytes,$o+8);$rawPtr=[BitConverter]::ToUInt32($bytes,$o+20)
            if($importDirRva -ge $va -and $importDirRva -lt ($va+$vs)){$importFileOff=$rawPtr+($importDirRva-$va);break}
        }
        Assert-Emu ($null -ne $importFileOff) 'failed to locate import directory'
        foreach($badFt in @([uint32]$rvas.static.AddCdecl,[uint32]0x100,[uint32]([BitConverter]::ToUInt32($bytes,$importFileOff+16)+1))){
            $mut=[byte[]]$bytes.Clone()
            [Array]::Copy([BitConverter]::GetBytes($badFt),0,$mut,$importFileOff+16,4)
            [IO.File]::WriteAllBytes($bad,$mut)
            Denied (Invoke-Emu $req) 'invalid-pe'
        }
        $mut=[byte[]]$bytes.Clone()
        $flags=[BitConverter]::ToUInt32($mut,$secOff+36) -bor [uint32]2147483648 -bor [uint32]536870912
        [Array]::Copy([BitConverter]::GetBytes([uint32]$flags),0,$mut,$secOff+36,4)
        [IO.File]::WriteAllBytes($bad,$mut);Denied (Invoke-Emu $req) 'rwx-section-unsupported'
        $req=Request @((Call BssRead));$req.calls[0].entryRva=$rvas.static.g_engine;Denied (Invoke-Emu $req) 'invalid-entry'
        $req=Request @((Call BssRead)) @{memoryWrites=@(@{rva=$rvas.static.AddCdecl;hex=''})}
        Denied (Invoke-Emu $req) 'invalid-request'
        $req=Request @((Call BssRead)) @{output=@{size=2};readbacks=@((Readback output 3))}
        Denied (Invoke-Emu $req) 'invalid-request'
    }
    Test-Group 'fixture files unchanged' {
        Assert-Emu ((Get-FileHash -LiteralPath "$sample/CoEmuFixture.x86.dll").Hash -eq $staticHash -and
            (Get-FileHash -LiteralPath "$sample/CoEmuFixtureCrt.x86.dll").Hash -eq $crtHash -and
            (Get-FileHash -LiteralPath "$sample/BlueBox.CoEmu.exe").Hash -eq $exeHash) 'fixture modified'
    }
}finally{
    $env:TEMP,$env:TMP=$oldTemp,$oldTmp
    try{
        if($registered){
            for($i=0;$i -lt 10;$i++){
                $hr=[CoEmuSandbox]::DeleteAppContainerProfile($profile)
                if($hr -eq 0){break}
                Start-Sleep -Milliseconds 100
            }
            Assert-Emu ($hr -eq 0) "profile cleanup failed: $hr"
        }
    }finally{
        if($created -and (Test-Path -LiteralPath $step)){
            $resolved=(Resolve-Path -LiteralPath $step).ProviderPath
            Assert-Emu ($resolved -eq $step -and [IO.Path]::GetDirectoryName($resolved) -eq $work -and
                !( (Get-Item -LiteralPath $resolved -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -and
                !(Get-ChildItem -LiteralPath $resolved -Recurse -Force -Attributes ReparsePoint|Select-Object -First 1)) 'unsafe test cleanup path'
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}
Assert-Emu (@(Get-Process -Name 'BlueBox.CoEmu' -ErrorAction SilentlyContinue).Count -eq 0) 'process residue'
Assert-Emu (!(Test-Path -LiteralPath $step) -and !(Test-Path -LiteralPath "$env:LOCALAPPDATA\Packages\$profile")) 'profile/test residue'
Write-Host "$passed/$($passed+$failed) PASS; $runs sandbox launches; peak job memory $peak bytes; 0 processes, 0 profiles, 0 test directories"
if($failed -or $passed -ne 18){exit 1}
exit 0
