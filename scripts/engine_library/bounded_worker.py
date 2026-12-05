"""Limit CPU-only reference probes to a private Windows job with a memory ceiling and timeout."""
import ctypes as ct
from ctypes import wintypes as wt
import subprocess

class Basic(ct.Structure):
    _fields_=[('processTime',ct.c_int64),('jobTime',ct.c_int64),('flags',wt.DWORD),('minWS',ct.c_size_t),('maxWS',ct.c_size_t),('active',wt.DWORD),('affinity',ct.c_size_t),('priority',wt.DWORD),('schedule',wt.DWORD)]
class Counters(ct.Structure):
    _fields_=[('values',ct.c_uint64*6)]
class Extended(ct.Structure):
    _fields_=[('basic',Basic),('io',Counters),('processMemory',ct.c_size_t),('jobMemory',ct.c_size_t),('peakProcess',ct.c_size_t),('peakJob',ct.c_size_t)]

def execute(args,timeout=24):
    kernel=ct.WinDLL('kernel32',use_last_error=True)
    create=kernel.CreateJobObjectW;create.argtypes=[wt.LPVOID,wt.LPCWSTR];create.restype=wt.HANDLE
    assign=kernel.AssignProcessToJobObject;assign.argtypes=[wt.HANDLE,wt.HANDLE];assign.restype=wt.BOOL
    configure=kernel.SetInformationJobObject;configure.argtypes=[wt.HANDLE,ct.c_int,wt.LPVOID,wt.DWORD];configure.restype=wt.BOOL
    close=kernel.CloseHandle;close.argtypes=[wt.HANDLE];close.restype=wt.BOOL
    handle=create(None,None)
    if not handle:raise ct.WinError(ct.get_last_error())
    try:
        limits=Extended()
        limits.basic.flags=0x2000|0x200|0x8  # kill on close, job memory, one process
        limits.basic.active=1;limits.jobMemory=384*1024*1024
        if not configure(handle,9,ct.byref(limits),ct.sizeof(limits)):raise ct.WinError(ct.get_last_error())
        with subprocess.Popen(args,stdout=subprocess.DEVNULL,stderr=subprocess.PIPE,creationflags=subprocess.CREATE_NO_WINDOW) as proc:
            try:
                if not assign(handle,int(proc._handle)):raise ct.WinError(ct.get_last_error())
                _,err=proc.communicate(timeout=timeout)
                return proc.returncode,err
            finally:
                if proc.poll() is None:proc.kill();proc.communicate()
    finally:close(handle)
