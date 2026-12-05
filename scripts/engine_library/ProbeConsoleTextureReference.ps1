param(
    [Parameter(Mandatory = $true)][string]$Original,
    [Parameter(Mandatory = $true)][string]$Root,
    [string]$PictureProbe = (Join-Path $PSScriptRoot 'ProbePictureFolderPorts.ps1')
)

$ErrorActionPreference = 'Stop'
# Windows PowerShell does not use GARbro.GUI.exe.config's binding redirects.
Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Reflection;

public static class ConsoleTextureReferenceBindings
{
    public static void Install(string directory)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
        {
            var name = new AssemblyName(args.Name).Name;
            switch (name)
            {
                case "BCnEncoder":
                case "System.Memory":
                case "System.Buffers":
                case "System.Runtime.CompilerServices.Unsafe":
                case "CommunityToolkit.HighPerformance":
                    return Assembly.LoadFrom(Path.Combine(directory, name + ".dll"));
                default:
                    return null;
            }
        };
    }
}
'@
[ConsoleTextureReferenceBindings]::Install((Resolve-Path -LiteralPath $Original).Path)
& $PictureProbe -Original $Original -Root $Root
