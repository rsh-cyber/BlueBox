#requires -Version 7.2
# Preflight only. Does not launch, restore or change the assembly, or change protection settings.
param([Parameter(Mandatory)][string]$TestAssembly)
$ErrorActionPreference='Stop'
$assembly=[IO.Path]::GetFullPath($TestAssembly)
if([IO.Path]::GetFileName($assembly) -ne 'BlueBox.Tests.dll'){throw 'Expected BlueBox.Tests.dll'}
try {
    $dir=Split-Path -Parent $assembly
    $dependencies=foreach($name in 'BlueBox.Tests.dll','BlueBox.Tests.runtimeconfig.json','BlueBox.Tests.deps.json','BlueBox.Core.dll','BlueBox.dll'){
        $file=Get-Item -LiteralPath (Join-Path $dir $name) -Force
        if($file.PSIsContainer -or $file.Length -eq 0 -or $file.Attributes -band [IO.FileAttributes]::ReparsePoint) {throw "无效测试依赖 $name"}
        [pscustomobject]@{name=$name;bytes=$file.Length;sha256=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash}
    }
    [pscustomobject]@{state='readable';checkedUtc=[datetimeoffset]::UtcNow;files=@($dependencies);note='仅核对可读性，不能代替安全检查和实际回归。'}
} catch {
    [pscustomobject]@{state='blocked';checkedUtc=[datetimeoffset]::UtcNow;dependency=$assembly;reason=$_.Exception.Message}
    throw '测试环境受阻。依赖缺失或不可读，未执行的用例不能计为通过。'
}
