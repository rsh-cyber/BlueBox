#requires -Version 7.6
param([string]$Library='D:\galtool\解包文件夹\解包文件夹',[string]$Out=(Join-Path $PSScriptRoot '..\docs\旧工具格式接入清单.json'))
$ErrorActionPreference='Stop'
Add-Type -Path (Join-Path $PSHOME 'System.Formats.Nrbf.dll')

function Get-FileIdentity([string]$Path) {
    $file=Get-Item -LiteralPath $Path
    [ordered]@{file=$file.Name;bytes=$file.Length;sha256=(Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash}
}
function Get-TypeIdentity($Md,[System.Reflection.Metadata.EntityHandle]$Handle,$AssemblyName) {
    if ($Handle.IsNil) { return $null }
    if ($Handle.Kind -eq 'TypeDefinition') {
        $def=$Md.GetTypeDefinition([System.Reflection.Metadata.TypeDefinitionHandle]$Handle)
        $name=$Md.GetString($def.Name)
        $owner=$def.GetDeclaringType()
        if (!$owner.IsNil) { return (Get-TypeIdentity $Md $owner $AssemblyName)+'+'+$name }
        return $AssemblyName+'|'+$Md.GetString($def.Namespace)+'.'+$name
    }
    if ($Handle.Kind -ne 'TypeReference') { return $null }
    $ref=$Md.GetTypeReference([System.Reflection.Metadata.TypeReferenceHandle]$Handle)
    $scope=$ref.ResolutionScope
    $name=$Md.GetString($ref.Name)
    if ($scope.Kind -eq 'AssemblyReference') {
        $AssemblyName=$Md.GetString($Md.GetAssemblyReference([System.Reflection.Metadata.AssemblyReferenceHandle]$scope).Name)
    } elseif ($scope.Kind -eq 'TypeReference') {
        return (Get-TypeIdentity $Md $scope $AssemblyName)+'+'+$name
    }
    return $AssemblyName+'|'+$Md.GetString($ref.Namespace)+'.'+$name
}
function Get-RecordName($Value) {
    if ($null -eq $Value) { return 'null' }
    if ($Value -is [System.Formats.Nrbf.SerializationRecord]) {
        if ($Value.TypeName.FullName.StartsWith('GameRes.')) { return $Value.TypeName.FullName }
        return $Value.TypeName.Name
    }
    return $Value.GetType().Name
}
function Get-CaseRow([string]$Key,$Value) {
    $name=Get-RecordName $Value
    if ($name.StartsWith('GameRes.')) { $null=$dbCaseTypes.Add($name) }
    [ordered]@{key=$Key;valueType=$name}
}
function Get-Elements($Array,[int]$Count) {
    if ($Count -lt 0 -or $Count -gt 100000 -or $Array.Length -gt 100000 -or $Count -gt $Array.Length) {
        throw '配置列表长度超限或不一致。'
    }
    if ($Count -gt 0) {
        $data=$Array.GetArray($true)
        for ($i=0;$i -lt $Count;$i++) { Write-Output -NoEnumerate $data[$i] }
    }
}
function Get-Collection($Value) {
    $kind=Get-RecordName $Value
    $rows=[Collections.Generic.List[object]]::new()
    if ($Value -is [System.Formats.Nrbf.ClassRecord] -and $Value.TypeName.Name.Split([char]96)[0] -eq 'Dictionary') {
        if ($Value.HasMember('KeyValuePairs')) {
            $array=$Value.GetArrayRecord('KeyValuePairs')
            foreach ($entry in (Get-Elements $array $array.Length)) {
                $rows.Add((Get-CaseRow $entry.GetRawValue('key') $entry.GetRawValue('value')))
            }
        }
        return [ordered]@{kind='dictionary';count=$rows.Count;cases=@($rows | Sort-Object { $_.key } -CaseSensitive -Culture 'en-US')}
    }
    if ($Value -is [System.Formats.Nrbf.ClassRecord] -and $Value.TypeName.Name.Split([char]96)[0] -eq 'HashSet') {
        if ($Value.HasMember('Elements')) {
            $array=$Value.GetArrayRecord('Elements')
            foreach ($entry in (Get-Elements $array $array.Length)) { $rows.Add([string]$entry) }
        }
        return [ordered]@{kind='set';count=$rows.Count;entries=@($rows | Sort-Object -Culture 'en-US' -CaseSensitive)}
    }
    $array=$null
    if ($Value -is [System.Formats.Nrbf.ClassRecord] -and $Value.TypeName.Name.Split([char]96)[0] -eq 'List') {
        $array=$Value.GetArrayRecord('_items'); $count=$Value.GetInt32('_size')
    } elseif ($Value -is [System.Formats.Nrbf.ArrayRecord] -and $Value.GetType().Name -eq 'SZArrayOfRecords') {
        $array=$Value; $count=$array.Length
    }
    if ($null -ne $array) {
        foreach ($item in (Get-Elements $array $count)) {
            $label='#'+($rows.Count+1)
            if ($item -is [System.Formats.Nrbf.ClassRecord]) {
                foreach ($member in @('<OriginalTitle>k__BackingField','<Name>k__BackingField','Name')) {
                    if ($item.HasMember($member) -and $item.GetRawValue($member) -is [string] -and $item.GetString($member)) {
                        $label=$item.GetString($member); break
                    }
                }
            }
            $rows.Add((Get-CaseRow $label $item))
        }
        return [ordered]@{kind='list';count=$rows.Count;cases=$rows.ToArray()}
    }
    if ($Value -is [System.Formats.Nrbf.ArrayRecord]) {
        return [ordered]@{kind='parameterArray';type=$kind;elements=$Value.Length}
    }
    return [ordered]@{kind='parameter';type=$kind}
}

$assemblies=[Collections.Generic.List[object]]::new()
$nodes=[Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
foreach ($asm in @('GameRes','ArcFormats','ArcExtra','ArcLegacy')) {
    $path=Join-Path $Library ($asm+'.dll')
    $descriptor=Get-FileIdentity $path
    $stream=[IO.File]::OpenRead($path)
    $pe=[System.Reflection.PortableExecutable.PEReader]::new($stream)
    try {
        $md=[System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
        $descriptor.version=$md.GetAssemblyDefinition().Version.ToString()
        $descriptor.mvid=$md.GetGuid($md.GetModuleDefinition().Mvid).ToString()
        $assemblies.Add($descriptor)
        foreach ($h in $md.TypeDefinitions) {
            $def=$md.GetTypeDefinition($h)
            $identity=Get-TypeIdentity $md $h $asm
            $base=Get-TypeIdentity $md $def.BaseType $asm
            $contracts=foreach ($ih in $def.GetInterfaceImplementations()) {
                Get-TypeIdentity $md $md.GetInterfaceImplementation($ih).Interface $asm
            }
            $node=[pscustomobject]@{
                id=$identity;assembly=$asm;name=$md.GetString($def.Name);namespace=$md.GetString($def.Namespace)
                parent=$base;interfaces=@($contracts | Where-Object { $_ });tag=$null;definesTag=$false;magic=$null;definesSignature=$false
                abstract=[bool]($def.Attributes -band [Reflection.TypeAttributes]::Abstract)
            }
            foreach ($mh in $def.GetMethods()) {
                $method=$md.GetMethodDefinition($mh)
                $getTag=$md.StringComparer.Equals($method.Name,'get_Tag')
                $getSignature=$md.StringComparer.Equals($method.Name,'get_Signature')
                if (!$getTag -and !$getSignature) { continue }
                if ($getTag) { $node.definesTag=$true } else { $node.definesSignature=$true }
                if ($method.RelativeVirtualAddress -eq 0) { continue }
                $bytes=[System.Reflection.Metadata.PEReaderExtensions]::GetMethodBody($pe,$method.RelativeVirtualAddress).GetILBytes()
                if ($getSignature) {
                    if ($bytes.Length -eq 6 -and $bytes[0] -eq 0x20 -and $bytes[5] -eq 0x2a) {
                        $node.magic=[Convert]::ToHexString($bytes,1,4)
                    } elseif ($bytes.Length -eq 2 -and $bytes[0] -ge 0x17 -and $bytes[0] -le 0x1e -and $bytes[1] -eq 0x2a) {
                        $node.magic=[Convert]::ToHexString([BitConverter]::GetBytes([int]($bytes[0]-0x16)))
                    } elseif ($bytes.Length -eq 3 -and $bytes[0] -eq 0x1f -and $bytes[2] -eq 0x2a) {
                        $integer=if($bytes[1] -ge 128){[int]$bytes[1]-256}else{[int]$bytes[1]}
                        $node.magic=[Convert]::ToHexString([BitConverter]::GetBytes($integer))
                    }
                    continue
                }
                # ldstr <user-string token>; ret. Leave computed getter values unresolved.
                if ($bytes.Length -eq 6 -and $bytes[0] -eq 0x72 -and $bytes[5] -eq 0x2a) {
                    $handle=[System.Reflection.Metadata.Ecma335.MetadataTokens]::UserStringHandle(([BitConverter]::ToInt32($bytes,1) -band 0xffffff))
                    $node.tag=$md.GetUserString($handle)
                }
            }
            $nodes.Add($identity,$node)
        }
    } finally { $pe.Dispose(); $stream.Dispose() }
}
$groups=[Collections.Generic.List[object]]::new()
$aliasesList=[Collections.Generic.List[object]]::new()
$dbCaseTypes=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$dbPath=Join-Path $Library 'GameData\Formats.dat'
$db=Get-FileIdentity $dbPath
if ($db.bytes -gt 32MB) { throw '配置数据库超出支持范围。' }
$stream=[IO.File]::OpenRead($dbPath)
$plain=[IO.MemoryStream]::new()
try {
    $header=[byte[]]::new(12); $stream.ReadExactly($header)
    if ([Text.Encoding]::ASCII.GetString($header,0,8) -ne 'GARbroDB') { throw '未知的 Formats.dat 包头。' }
    $db.containerVersion=[BitConverter]::ToInt32($header,8)
    $z=[IO.Compression.ZLibStream]::new($stream,[IO.Compression.CompressionMode]::Decompress,$true)
    try {
        $buffer=[byte[]]::new(65536)
        while (($n=$z.Read($buffer,0,$buffer.Length)) -gt 0) {
            if ($plain.Length+$n -gt 32MB) { throw '配置数据库展开长度超出支持范围。' }
            $plain.Write($buffer,0,$n)
        }
    } finally { $z.Dispose() }
    $plain.Position=0
    $root=[System.Formats.Nrbf.NrbfDecoder]::DecodeClassRecord($plain,$null,$true)
    if ($root.TypeName.FullName -ne 'GameRes.SchemeDataBase') { throw '配置数据库根记录不符。' }
    $db.version=$root.GetInt32('Version')
    $schemePairs=$root.GetClassRecord('SchemeMap').GetArrayRecord('KeyValuePairs')
    foreach ($pair in (Get-Elements $schemePairs $schemePairs.Length)) {
        $cfg=$pair.GetClassRecord('value')
        $fields=[ordered]@{}
        foreach ($m in $cfg.MemberNames) { $fields[$m]=Get-Collection $cfg.GetRawValue($m) }
        $groups.Add([ordered]@{tag=$pair.GetString('key');type=$cfg.TypeName.FullName;fields=$fields;support='reference-only'})
    }
    $aliases=$root.GetClassRecord('GameMap').GetArrayRecord('KeyValuePairs')
    foreach ($pair in (Get-Elements $aliases $aliases.Length)) {
        $aliasesList.Add([ordered]@{key=$pair.GetString('key');title=$pair.GetString('value')})
    }
} finally { $plain.Dispose(); $stream.Dispose() }

$partial=@{
    'GameRes.Formats.BGI.ArcOpener'='PackFile 32 字节目录、原始与既有 DSC/BW 等载荷；本轮以构造包验收。'
    'GameRes.Formats.AdvDx.PkdOpener'='PACK 的 AdvDX PKD 布局，目录逐项验证、明文和单字节变换流式导出，构造包验收。'
    'GameRes.Formats.RealLive.G00Format'='G00 0 型 BGR 与 2 型 BGRA 分块转 PNG，1 型调色板待真实样本验证。'
    'GameRes.Formats.RealLive.G00Opener'='G00/v2 正长度与同偏移重用区域，保留区域号、坐标、原点和画布。'
    'GameRes.Formats.RealLive.NwaAudio'='NWA 原始 PCM 和分块差分 PCM 转 WAV，位深和压缩参数依实际验收记录。'
    'GameRes.Formats.RealLive.OvkOpener'='OVK 16 字节目录及独立 Vorbis 音轨，校验页和 CRC，保留包名与轨道编号。'
    'GameRes.Formats.BGI.Arc2Opener'='ARC20 校验目录边界，按来源和序号导出。DSC 1.00 展开；支持部分已编译场景的静态文案。'
    'GameRes.Formats.BGI.BgiAudio'='BW 封装内通过包头、页序和 CRC 检查的单流 Vorbis 音频。'
    'GameRes.Formats.BGI.CompressedBGFormat'='CompressedBG v1/v2 的 8、24、32 位有界解码和 PNG 导出；其他位深保留原件。'
    'GameRes.Formats.CatSystem.Hg3Format'='HG-3 v3.00：24/32 位整帧无损图像、JPEG 及独立透明层转 PNG。'
    'GameRes.Formats.CatSystem.Hg3Opener'='HG-3 v3.00 多帧按编号导出，保存裁切尺寸、偏移和画布信息。'
    'GameRes.Formats.KiriKiri.Xp3Opener'='吉里吉里 XP3 标准目录与资源分段，以及已验证的名称映射和 Cx 配置（mask 0x204、offset 0x2F9 及相应控制表与排列）。按条目恢复载荷并核验完整性，包括图片、音频、剧本和影片。KAG 与 TextStream 模式 0、1、2 可在支持范围内整理。'
    'GameRes.Formats.KiriKiri.TlgFormat'='TLG5 与已支持包装中的 TLG5 解码转 PNG。TLG6 保留原件。'
    'GameRes.Formats.RenPy.RpaOpener'='Ren''Py RPA-2.0 / RPA-3.0 的 zlib 索引、受限数据类型、条目前缀与分段拼接。'
    'GameRes.Formats.RPGMaker.RgssOpener'='RGSSAD 版本 1、3 的目录及滚动异或载荷，单项 256 MiB 上限。'
    'GameRes.Formats.NScripter.SarOpener'='SAR 明文目录，支持原始条目以及按扩展名识别的 SPB 转 BMP。NBZ 待实现。'
    'GameRes.Formats.NScripter.NsaOpener'='NSA 明文目录，支持原始条目、LZSS 及 SPB 转 BMP。NBZ、未知压缩或加密变体需另行验证。'
    'GameRes.Formats.NScripter.Ns2Opener'='NS2 明文引号目录、顺序载荷以及按扩展名识别的 SPB 转 BMP。NBZ 待实现。'
    'GameRes.Formats.YuRis.YpfOpener'='YU-RIS YPF 已验证的目录与压缩布局。按包探测支持范围。'
    'GameRes.Formats.Softpal.Pac2Opener'='Softpal AMUSE PAC 的已验证目录、条目和校验。'
    'GameRes.Formats.Softpal.PgdGeFormat'='Softpal GE2/GE3 转 PNG。'
    'GameRes.Formats.Softpal.Pgd3Format'='依赖可定位基底的 PGD3 差分还原。'
    'GameRes.Formats.Bruns.EencFormat'='Bruns EENC/EENZ 资源外层。'
    'GameRes.Formats.CatSystem.IntOpener'='明文 KIF，目录与条目范围需通过验证。'
    'GameRes.Formats.Um3Audio'='Bruns 样本中的 UM3 音频外层与已验证的 Ogg 载荷。'
    'GameRes.Formats.RealLive.SeenOpener'='AVG32 PACL 已验证目录与 TPC32 场景载荷。'
    'GameRes.Formats.RealLive.PdtFormat'='PDT10 图像转 PNG。'
}
$formats=[Collections.Generic.List[object]]::new()
$schemes=[Collections.Generic.List[object]]::new()
$roots=@('GameRes|GameRes.ArchiveFormat','GameRes|GameRes.ImageFormat','GameRes|GameRes.AudioFormat','GameRes|GameRes.ScriptFormat')
foreach ($node in $nodes.Values) {
    if ($node.abstract) { continue }
    $stack=[Collections.Generic.Stack[string]]::new(); $stack.Push($node.id)
    $ancestors=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    while ($stack.Count) {
        $next=$stack.Pop()
        if (!$ancestors.Add($next) -or !$nodes.ContainsKey($next)) { continue }
        $item=$nodes[$next]
        if ($item.parent) { $stack.Push($item.parent) }
        foreach ($iface in $item.interfaces) { $stack.Push($iface) }
    }
    $full=$node.id.Split('|',2)[1]
    $rootClass=$roots | Where-Object { $ancestors.Contains($_) } | Select-Object -First 1
    if ($rootClass) {
        $entry=[ordered]@{assembly=$node.assembly+'.dll';family=$node.namespace;type=$node.name;fullName=$full
            category=$rootClass.Substring($rootClass.LastIndexOf('.')+1);tag=$null;support='unverified'}
        $current=$node
        while ($null -ne $current) {
            if ($current.definesTag) { $entry.tag=$current.tag; break }
            if (!$current.parent -or !$nodes.ContainsKey($current.parent)) { break }
            $current=$nodes[$current.parent]
        }
        $current=$node
        while ($null -ne $current) {
            if ($current.definesSignature) {
                if ($current.magic) { $entry.signatureHex=$current.magic }
                break
            }
            if (!$current.parent -or !$nodes.ContainsKey($current.parent)) { break }
            $current=$nodes[$current.parent]
        }
        $current=$node
        while ($current.parent -and $nodes.ContainsKey($current.parent) -and $nodes[$current.parent].assembly -eq $node.assembly) { $current=$nodes[$current.parent] }
        if ($node.assembly -ne 'GameRes' -and $current.parent -notin $roots) { $entry.additionalInheritanceMatch=$true }
        if ($partial.ContainsKey($full)) { $entry.support='partial'; $entry.scope=$partial[$full] }
        $formats.Add($entry)
    }
    $contracts=@($ancestors | Where-Object { $_ -ne $node.id -and (
        $_ -eq 'GameRes|GameRes.ResourceScheme' -or $_ -match '\.(?:I(?:[A-Z][A-Za-z0-9]*)?(?:Crypt|Cipher|Encryption|Decryptor|Decryption)(?:[A-Za-z0-9]*)|KeyDecryptBase)$'
    ) } | Sort-Object -CaseSensitive)
    if ($contracts.Count -gt 0 -or $dbCaseTypes.Contains($full)) {
        $schemes.Add([ordered]@{assembly=$node.assembly+'.dll';fullName=$full;contracts=$contracts;referencedByCase=$dbCaseTypes.Contains($full);support='reference-only'})
    }
}
$tags=@{}
foreach ($row in $formats) { if ($row.tag) { $tags[$row.tag]=@($tags[$row.tag])+@( ($row.assembly+'|'+$row.fullName) ) } }
foreach ($group in $groups) { $group.handlers=@($tags[$group.tag] | Where-Object { $_ } | Sort-Object -CaseSensitive) }
$fileset=@(Get-ChildItem -File -LiteralPath (Join-Path $Library 'GameData') | Sort-Object Name | ForEach-Object { Get-FileIdentity $_.FullName })
$pluginCount=@($formats | Where-Object { $_.assembly -ne 'GameRes.dll' }).Count
$catalog=[ordered]@{
    schemaVersion=2
    scope='本机发布版中三个格式程序集及 GameRes 基础程序集的具体格式处理类。跨程序集追踪直接与间接继承，tag 取自可静态确认的常量属性。另列带明确接口、基类或数据库类型引用的配置和解码类。'
    key='assembly + fullName'
    supportLabels=[ordered]@{partial='蓝匣有独立实现，覆盖范围见 scope 与样本报告';unverified='待核对或实现，本行不构成解包能力声明';'reference-only'='参考配置或类型，逐项实现与验证另计'}
    notes=@('count 为格式处理类数量，一个类可对应多种变体。additionalInheritanceMatch 标记旧版插件清单遗漏的跨程序集派生类型。signatureHex 仅收录可静态确认的非零常量主签名，按文件字节序记录，作为核对线索。','configurationGroups 为 Formats.dat 自带配置分组。集合条目可为作品名、别名、数值标识或预设；重复引用按原分组保留。参数数组记录类型与长度。','exeAliases 保留数据库中的原键与作品名。exe 名本身不证明引擎或加密方式。','schemeTypes 按本文列出的接口、基类与具名配置中出现的类型收录。处理器内部的变换或运行时计算的配置可能没有单独类型或目录项。','数据来自元数据和只读 NRBF 记录；此清单不包含 GARbro 可执行代码、密钥值和解码实现。')
    sourceAssemblies=$assemblies.ToArray();sourceDatabase=$db;gameDataFiles=$fileset
    count=$formats.Count;pluginCount=$pluginCount;baseAssemblyCount=$formats.Count-$pluginCount
    formats=@($formats | Sort-Object { $_.assembly },{ $_.fullName } -CaseSensitive -Culture 'en-US')
    blueBoxExtensions=@([ordered]@{format='PSB/SCN';scope='支持部分明文 PSB v2/v3 的场景树，提取静态台词、发言人及 voice 引用。可读取游戏目录中的松散 .scn 和已提取的剧本，保留来源路径。';evidence='配音分为已核验的本地文件和仅能定位的封包目录项。';sample='真爱の百合は赤く染まる'})
    schemeTypes=@($schemes | Sort-Object { $_.assembly },{ $_.fullName } -CaseSensitive -Culture 'en-US')
    configurationGroups=@($groups | Sort-Object { $_.tag } -CaseSensitive -Culture 'en-US')
    exeAliases=@($aliasesList | Sort-Object { $_.key } -CaseSensitive -Culture 'en-US')
}
$json=ConvertTo-Json -InputObject $catalog -Depth 12
$target=[IO.Path]::GetFullPath($Out)
$temp=$target+'.'+[guid]::NewGuid().ToString('N')+'.tmp'
try {
    [IO.File]::WriteAllText($temp,$json+[Environment]::NewLine,[Text.UTF8Encoding]::new($false))
    [IO.File]::Move($temp,$target,$true)
} finally { if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) } }
[pscustomobject]@{formats=$catalog.count;plugins=$pluginCount;baseAssembly=$catalog.baseAssemblyCount;groups=$groups.Count;aliases=$aliasesList.Count}
