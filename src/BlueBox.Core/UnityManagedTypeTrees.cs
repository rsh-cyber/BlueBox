using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace BlueBox.Core;

internal sealed class UnityManagedTypeTrees : IDisposable
{
    internal const int MaxNodes = 4096;
    private const int MaxAssemblies = 128;
    private const int MaxAssemblyBytes = 32 * 1024 * 1024;
    private const int MaxMetadataBytes = 128 * 1024 * 1024;
    private const int MaxTypeDefinitions = 65535;
    private const int MaxCachedLayouts = 4096;
    private const int MaxCachedNodes = 131072;
    private const int MaxLegacyObjects = 50000;
    private const int MaxTypeDepth = 24;
    private const int MaxSignatureBytes = 512;
    private const string ArchiveUri = "archive:/";

    private readonly string sourceRoot;
    private readonly ProjectDocument document;
    private readonly CancellationToken cancellation;
    private readonly ILookup<(string Leaf, long PathId), AssetRecord> scripts;
    private readonly Dictionary<string, Dictionary<(int Class, long PathId, long Offset, long Size), UnityScriptObject>?> sourceIndexes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ManagedImage?> assemblies = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(ManagedImage Image, string Namespace, string Class, int Format, bool BigEndian, int EditorPrefix), UnityTextLayout?> layouts = new();
    private int metadataBytes;
    private int indexedTypes;
    private int cachedNodes;
    private int legacyObjects;

    internal UnityManagedTypeTrees(ProjectSession project, CancellationToken cancellationToken)
    {
        document = project.Document;
        sourceRoot = document.SourceRoot;
        cancellation = cancellationToken;
        scripts = project.Assets.Where(asset => asset is { UnityClassId: 115, UnityScript: not null })
            .ToLookup(asset => (MemberLeaf(asset.UnityScript!.Member), asset.UnityScript!.PathId));
    }

    internal UnityTextLayout? Resolve(AssetRecord behaviour, out string? evidence)
    {
        evidence = null;
        if (behaviour.UnityClassId != 114) return null;
        var metadata = CurrentMetadata(behaviour);
        if (metadata?.Layout is { } embedded) return embedded;
        if (metadata?.ManagedFormat is not (>= 13 and <= 22) || metadata.Script == null) return null;

        var source = FindScript(behaviour);
        if (source?.UnityScript is not { ClassName: { Length: > 0 and <= 1024 } className,
            AssemblyName: { Length: > 0 } assembly } script || script.Namespace?.Length > 1024)
            return null;

        try
        {
            string? behaviourData = DataDirectory(behaviour.Package);
            string? scriptData = DataDirectory(source.Package);
            if (behaviourData == null || scriptData == null || !Same(behaviourData, scriptData)) return null;
            string managed = SafeFiles.Child(behaviourData, "Managed");
            var image = OpenAssembly(managed, assembly);
            if (image == null) return null;
            string classNamespace = script.Namespace ?? "";
            string fullName = Qualify(classNamespace, className.Replace('/', '+'));
            int format = metadata.ManagedFormat.Value;
            var key = (image, classNamespace, className, format, metadata.ManagedBigEndian, metadata.ManagedEditorPrefixBytes);
            if (!layouts.TryGetValue(key, out var layout))
            {
                if (layouts.Count >= MaxCachedLayouts || cachedNodes >= MaxCachedNodes) return null;
                try
                {
                    var builder = new LayoutBuilder(this, managed, format, metadata.ManagedBigEndian, metadata.ManagedEditorPrefixBytes);
                    layout = builder.Build(image, fullName);
                    if (layout?.Fields.Length > MaxCachedNodes - cachedNodes) layout = null;
                }
                catch (Exception error) when (ReadFailure(error)) { }
                cachedNodes += layout?.Fields.Length ?? 0;
                layouts.Add(key, layout);
            }
            if (layout != null)
            {
                string path = Path.GetRelativePath(sourceRoot, image.Path).Replace('\\', '/');
                evidence = $"MonoScript (115) {source.Id} · {script.Member} pathID={script.PathId} · {fullName} · PE metadata {path}";
            }
            return layout;
        }
        catch (Exception error) when (ReadFailure(error)) { return null; }
    }

    internal AssetRecord? FindScript(AssetRecord behaviour)
    {
        var metadata = CurrentMetadata(behaviour);
        if (metadata?.Script is not { FileId: >= 0, PathId: not 0, Member: { Length: > 0 } member } pointer) return null;
        string target = NormalizeMember(member);
        string package = NormalizeMember(behaviour.Package);
        var entries = scripts[(MemberLeaf(target), pointer.PathId)];
        bool archive = member.StartsWith(ArchiveUri, StringComparison.OrdinalIgnoreCase);
        var local = entries.Where(asset => Same(NormalizeMember(asset.Package), package)).ToArray();
        var matching = local.Where(asset => Same(NormalizeMember(asset.UnityScript!.Member), target)).Take(2).ToArray();
        if (matching.Length == 0 && pointer.FileId > 0)
        {
            string directory = MemberDirectory(package);
            if (!archive)
            {
                string packagePath = directory.Length == 0 ? target : directory + "/" + target;
                matching = entries.Where(asset => Same(NormalizeMember(asset.Package), packagePath)).Take(2).ToArray();
            }
            else
            {
                string leaf = MemberLeaf(target);
                matching = local.Where(asset => Same(NormalizeMember(asset.UnityScript!.Member), leaf)).Take(2).ToArray();
                if (matching.Length == 0)
                {
                    var external = entries.Where(asset => Same(MemberDirectory(NormalizeMember(asset.Package)), directory));
                    matching = external.Where(asset => Same(NormalizeMember(asset.UnityScript!.Member), target)).Take(2).ToArray();
                    if (matching.Length == 0)
                        matching = external.Where(asset => Same(NormalizeMember(asset.UnityScript!.Member), leaf)).Take(2).ToArray();
                }
            }
        }
        if (matching.Length != 1) return null;
        CurrentMetadata(matching[0]);
        return matching[0];
    }

    private UnityScriptObject? CurrentMetadata(AssetRecord asset)
    {
        var old = asset.UnityScript;
        if (old == null || old.LayoutIndexed || old.Layout != null || old.ManagedFormat != null ||
            asset.UnityClassId == 115 && old.ClassName != null && old.AssemblyName != null ||
            asset.UnityClassId is not (114 or 115) || !Path.IsPathFullyQualified(sourceRoot)) return old;
        try
        {
            string path = SourcePath(asset.Package);
            if (!sourceIndexes.TryGetValue(path, out var index))
            {
                if (sourceIndexes.Count >= MaxAssemblies || legacyObjects >= MaxLegacyObjects) return old;
                try
                {
                    ProjectOrganizer.CheckPath(sourceRoot, path);
                    using var file = File.OpenRead(path);
                    if (SourceMatches(file, path))
                        index = LegacyArchives.IndexUnityScriptObjects(file, sourceRoot, cancellation, MaxLegacyObjects - legacyObjects);
                }
                catch (Exception error) when (ReadFailure(error)) { }
                legacyObjects += index?.Count ?? 0;
                sourceIndexes.Add(path, index);
            }
            if (index != null && index.TryGetValue((asset.UnityClassId.Value, old.PathId, asset.Offset, asset.StoredSize), out var updated) &&
                Same(NormalizeMember(old.Member), NormalizeMember(updated.Member)))
                asset.UnityScript = updated;
        }
        catch (Exception error) when (ReadFailure(error)) { }
        return asset.UnityScript;
    }

    private bool SourceMatches(FileStream file, string path)
    {
        if (!document.SourceFingerprints.TryGetValue(path, out string? expected)) return true;
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        int count;
        while ((count = file.Read(buffer)) > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            digest.AppendData(buffer, 0, count);
        }
        return Same(Convert.ToHexString(digest.GetHashAndReset()), expected);
    }

    private string SourcePath(string relative) => SafeFiles.Child(sourceRoot,
        relative.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));

    private string? DataDirectory(string package)
    {
        if (!Path.IsPathFullyQualified(sourceRoot)) return null;
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceRoot));
        for (string? directory = Path.GetDirectoryName(SourcePath(package)); directory != null; directory = Path.GetDirectoryName(directory))
        {
            if (Path.GetFileName(directory).EndsWith("_Data", StringComparison.OrdinalIgnoreCase)) return directory;
            if (Same(directory, root)) break;
        }
        return null;
    }

    private ManagedImage? OpenAssembly(string directory, string assembly)
    {
        cancellation.ThrowIfCancellationRequested();
        if (assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) assembly = assembly[..^4];
        if (assembly.Length is 0 or > 200 || assembly != assembly.Trim() || assembly.EndsWith('.') ||
            assembly.IndexOfAny(['/', '\\', ':']) >= 0 || assembly.Any(char.IsControl)) return null;
        string path = SafeFiles.Child(directory, assembly + ".dll");
        if (assemblies.TryGetValue(path, out var cached)) return cached;
        if (assemblies.Count >= MaxAssemblies || metadataBytes >= MaxMetadataBytes) return null;

        ManagedImage? image = null;
        PEReader? pe = null;
        try
        {
            ProjectOrganizer.CheckPath(sourceRoot, path);
            using var file = File.OpenRead(path);
            if (file.Length is <= 0 or > MaxAssemblyBytes) return null;
            pe = new(file, PEStreamOptions.PrefetchMetadata);
            if (!pe.HasMetadata || pe.GetMetadata().Length > MaxMetadataBytes - metadataBytes) return null;
            var reader = pe.GetMetadataReader(MetadataReaderOptions.None);
            if (!reader.IsAssembly || reader.TypeDefinitions.Count > MaxTypeDefinitions - indexedTypes ||
                !Same(reader.GetString(reader.GetAssemblyDefinition().Name), assembly)) return null;
            image = new ManagedImage(pe, path, assembly, reader, cancellation);
            indexedTypes += reader.TypeDefinitions.Count;
            metadataBytes += pe.GetMetadata().Length;
            pe = null;
            return image;
        }
        catch (Exception error) when (ReadFailure(error)) { return null; }
        finally
        {
            pe?.Dispose();
            assemblies.Add(path, image);
        }
    }

    private static string NormalizeMember(string name)
    {
        string normalized = name.Replace('\\', '/');
        return normalized.StartsWith(ArchiveUri, StringComparison.OrdinalIgnoreCase) ? normalized[ArchiveUri.Length..].TrimStart('/') : normalized;
    }

    private static string MemberDirectory(string name)
    {
        int slash = name.LastIndexOf('/');
        return slash >= 0 ? name[..slash] : "";
    }

    private static string MemberLeaf(string name)
    {
        string normalized = NormalizeMember(name);
        return normalized[(normalized.LastIndexOf('/') + 1)..].ToUpperInvariant();
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string Qualify(string ns, string name) => ns.Length == 0 ? name : ns + "." + name;
    private static bool ReadFailure(Exception error) => error is IOException or UnauthorizedAccessException or
        InvalidDataException or BadImageFormatException or ArgumentException or InvalidOperationException or OverflowException;

    public void Dispose()
    {
        foreach (var assembly in assemblies.Values) assembly?.Dispose();
    }

    private sealed class ManagedImage : IDisposable
    {
        private readonly PEReader pe;
        internal string Path { get; }
        internal string Assembly { get; }
        internal MetadataReader Reader { get; }
        internal Dictionary<string, TypeDefinitionHandle> Types { get; } = new(StringComparer.Ordinal);

        internal ManagedImage(PEReader pe, string path, string assembly, MetadataReader reader, CancellationToken token)
        {
            this.pe = pe;
            Path = path;
            Assembly = assembly;
            Reader = reader;
            foreach (var handle in reader.TypeDefinitions)
            {
                token.ThrowIfCancellationRequested();
                var identity = DefinitionName(handle, 0);
                if (!Types.TryAdd(identity.FullName, handle))
                    throw new InvalidDataException("Duplicate Unity managed type definition.");
            }
        }

        internal TypeName DefinitionName(TypeDefinitionHandle handle, int depth)
        {
            if (depth >= MaxTypeDepth) throw new InvalidDataException("Unity managed type nesting limit exceeded.");
            var definition = Reader.GetTypeDefinition(handle);
            var declaring = definition.GetDeclaringType();
            string name = ReadName(definition.Name);
            if (declaring.IsNil) return new(Assembly, ReadName(definition.Namespace), name);
            var parent = DefinitionName(declaring, depth + 1);
            string nested = parent.Name + "+" + name;
            if (nested.Length > 1024) throw new InvalidDataException("Unity managed type name is too long.");
            return parent with { Name = nested };
        }

        internal TypeName ReferenceName(TypeReferenceHandle handle, int depth)
        {
            if (depth >= MaxTypeDepth) throw new InvalidDataException("Unity managed type reference nesting limit exceeded.");
            var reference = Reader.GetTypeReference(handle);
            string name = ReadName(reference.Name);
            var scope = reference.ResolutionScope;
            if (scope.Kind == HandleKind.TypeReference)
            {
                var parent = ReferenceName((TypeReferenceHandle)scope, depth + 1);
                string nested = parent.Name + "+" + name;
                if (nested.Length > 1024) throw new InvalidDataException("Unity managed type name is too long.");
                return parent with { Name = nested };
            }
            string assembly = scope.Kind switch
            {
                HandleKind.AssemblyReference => ReadName(Reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name),
                HandleKind.ModuleDefinition => Assembly,
                _ => throw new InvalidDataException("Unity managed type has an unsupported scope.")
            };
            return new(assembly, ReadName(reference.Namespace), name);
        }

        internal string ReadName(StringHandle handle)
        {
            string name = Reader.GetString(handle);
            if (name.Length > 1024 || name.Any(char.IsControl)) throw new InvalidDataException("Invalid Unity managed metadata name.");
            return name;
        }

        public void Dispose() => pe.Dispose();
    }

    private sealed record TypeName(string Assembly, string Namespace, string Name)
    {
        internal string FullName => Qualify(Namespace, Name);
    }

    private abstract record Signature;
    private sealed record Primitive(PrimitiveTypeCode Code) : Signature;
    private sealed record Named(TypeName Type, ImmutableArray<Signature> Arguments = default) : Signature;
    private sealed record Vector(Signature Element) : Signature;
    private sealed record Unsupported : Signature;

    private sealed class SignatureReader(ManagedImage image)
    {
        private static readonly Unsupported Ignored = new();

        internal Signature ReadHandle(EntityHandle handle, ImmutableArray<Signature> arguments)
        {
            if (handle.IsNil) return Ignored;
            return handle.Kind switch
            {
                HandleKind.TypeSpecification => ReadSignature(image.Reader.GetTypeSpecification((TypeSpecificationHandle)handle).Signature, arguments, field: false),
                HandleKind.TypeDefinition or HandleKind.TypeReference => ReadNamed(handle),
                _ => Ignored
            };
        }

        internal Signature ReadField(FieldDefinition field, ImmutableArray<Signature> arguments) =>
            ReadSignature(field.Signature, arguments, field: true);

        private Named ReadNamed(EntityHandle handle)
        {
            if (handle.IsNil) throw new InvalidDataException("Unity managed type handle is missing.");
            return handle.Kind switch
            {
                HandleKind.TypeDefinition => new(image.DefinitionName((TypeDefinitionHandle)handle, 0)),
                HandleKind.TypeReference => new(image.ReferenceName((TypeReferenceHandle)handle, 0)),
                _ => throw new InvalidDataException("Invalid Unity managed type handle.")
            };
        }

        private Signature ReadSignature(BlobHandle handle, ImmutableArray<Signature> arguments, bool field)
        {
            var blob = image.Reader.GetBlobReader(handle);
            if (blob.Length > MaxSignatureBytes)
                throw new InvalidDataException("Unity managed field signature is too large.");
            if (field && blob.ReadSignatureHeader().Kind != SignatureKind.Field)
                throw new InvalidDataException("Invalid Unity managed field signature header.");
            var result = ReadType(ref blob, arguments, 0);
            if (blob.RemainingBytes != 0) throw new InvalidDataException("Trailing Unity managed signature data.");
            return result;
        }

        private Signature ReadType(ref BlobReader blob, ImmutableArray<Signature> arguments, int depth)
        {
            if (depth >= MaxTypeDepth) throw new InvalidDataException("Unity managed signature nesting limit exceeded.");
            var code = blob.ReadSignatureTypeCode();
            switch (code)
            {
                case SignatureTypeCode.Boolean or SignatureTypeCode.Char or SignatureTypeCode.SByte or SignatureTypeCode.Byte or
                    SignatureTypeCode.Int16 or SignatureTypeCode.UInt16 or SignatureTypeCode.Int32 or SignatureTypeCode.UInt32 or
                    SignatureTypeCode.Int64 or SignatureTypeCode.UInt64 or SignatureTypeCode.Single or SignatureTypeCode.Double or
                    SignatureTypeCode.String:
                    return new Primitive((PrimitiveTypeCode)code);
                case SignatureTypeCode.TypeHandle:
                    return ReadNamed(blob.ReadTypeHandle());
                case SignatureTypeCode.SZArray:
                    return new Vector(ReadType(ref blob, arguments, depth + 1));
                case SignatureTypeCode.GenericTypeInstance:
                    if (blob.ReadSignatureTypeCode() != SignatureTypeCode.TypeHandle)
                        throw new InvalidDataException("Invalid Unity managed generic signature.");
                    var type = ReadNamed(blob.ReadTypeHandle());
                    int length = ReadCount(ref blob);
                    if (length == 0) throw new InvalidDataException("Unity managed generic type has no arguments.");
                    var parameters = ImmutableArray.CreateBuilder<Signature>(length);
                    for (int i = 0; i < length; i++) parameters.Add(ReadType(ref blob, arguments, depth + 1));
                    return type with { Arguments = parameters.MoveToImmutable() };
                case SignatureTypeCode.GenericTypeParameter:
                    int index = blob.ReadCompressedInteger();
                    return !arguments.IsDefault && (uint)index < arguments.Length ? arguments[index] : Ignored;
                case SignatureTypeCode.RequiredModifier or SignatureTypeCode.OptionalModifier:
                    if (blob.ReadTypeHandle().IsNil) throw new InvalidDataException("Invalid Unity managed signature modifier.");
                    return ReadType(ref blob, arguments, depth + 1);
                case SignatureTypeCode.Array:
                    ReadType(ref blob, arguments, depth + 1);
                    int rank = blob.ReadCompressedInteger();
                    int sizes = ReadCount(ref blob);
                    for (int i = 0; i < sizes; i++) blob.ReadCompressedInteger();
                    int bounds = ReadCount(ref blob);
                    if (rank < 1 || sizes > rank || bounds > rank) throw new InvalidDataException("Invalid Unity managed array rank.");
                    for (int i = 0; i < bounds; i++) blob.ReadCompressedSignedInteger();
                    return Ignored;
                case SignatureTypeCode.Pointer or SignatureTypeCode.ByReference or SignatureTypeCode.Pinned:
                    ReadType(ref blob, arguments, depth + 1);
                    return Ignored;
                case SignatureTypeCode.GenericMethodParameter:
                    blob.ReadCompressedInteger();
                    return Ignored;
                case SignatureTypeCode.Void or SignatureTypeCode.IntPtr or SignatureTypeCode.UIntPtr or SignatureTypeCode.Object or
                    SignatureTypeCode.TypedReference:
                    return Ignored;
                default:
                    throw new InvalidDataException("Unsupported Unity managed signature type.");
            }
        }

        private static int ReadCount(ref BlobReader blob)
        {
            // Count prefixes can exceed the actual blob size. Bound the count before allocating.
            int count = blob.ReadCompressedInteger();
            if (count > 32 || count > blob.RemainingBytes) throw new InvalidDataException("Unity managed signature count exceeds its bounds.");
            return count;
        }
    }

    private sealed class LayoutBuilder(UnityManagedTypeTrees catalog, string directory, int format, bool bigEndian, int editorPrefix)
    {
        private const int Align = 0x4000;
        private const TypeAttributes Serializable = (TypeAttributes)0x2000;
        private const FieldAttributes NonSerialized = (FieldAttributes)0x80;
        private readonly List<UnityTextField> fields = [];
        private readonly HashSet<(ManagedImage, TypeDefinitionHandle)> activeTypes = [];
        private int visitsRemaining = MaxNodes * 4;

        internal UnityTextLayout? Build(ManagedImage image, string fullName)
        {
            if (!image.Types.TryGetValue(fullName, out var handle)) return null;
            var definition = image.Reader.GetTypeDefinition(handle);
            if (definition.GetGenericParameters().Count != 0 || (definition.Attributes & TypeAttributes.Abstract) != 0) return null;
            Add(0, "MonoBehaviour", "Base");
            if (editorPrefix > 0) Add(1, "EditorExtension", "m_EditorObjectPrefix", editorPrefix);
            AddPointer(1, "GameObject", "m_GameObject");
            Add(1, "UInt8", "m_Enabled", 1, Align);
            AddPointer(1, "MonoScript", "m_Script");
            AddString(1, "m_Name");
            AppendFields(image, handle, default, 1, 0, root: true);
            return new(format, bigEndian, fields.ToArray());
        }

        private void AppendFields(ManagedImage image, TypeDefinitionHandle handle, ImmutableArray<Signature> arguments, int level, int depth, bool root)
        {
            Visit(depth);
            if (!activeTypes.Add((image, handle))) throw new InvalidDataException("Recursive Unity managed inline layout.");
            try
            {
                var definition = image.Reader.GetTypeDefinition(handle);
                var signatures = new SignatureReader(image);
                var baseType = signatures.ReadHandle(definition.BaseType, arguments) as Named;
                if (baseType == null) throw new InvalidDataException("Unity managed type has no supported base.");
                if (!IsTerminalBase(baseType.Type, root))
                {
                    var resolved = Definition(baseType.Type);
                    AppendFields(resolved.Image, resolved.Handle, baseType.Arguments, level, depth + 1, root);
                }

                foreach (var fieldHandle in definition.GetFields())
                {
                    Visit(depth);
                    var field = image.Reader.GetFieldDefinition(fieldHandle);
                    var attributes = field.Attributes;
                    if ((attributes & (FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.InitOnly | NonSerialized)) != 0)
                        continue;
                    bool visible = (attributes & FieldAttributes.FieldAccessMask) == FieldAttributes.Public;
                    bool unsupported = false, generated = false;
                    foreach (var attribute in field.GetCustomAttributes())
                    {
                        Visit(depth);
                        var constructor = image.Reader.GetCustomAttribute(attribute).Constructor;
                        var owner = constructor.Kind switch
                        {
                            HandleKind.MemberReference => image.Reader.GetMemberReference((MemberReferenceHandle)constructor).Parent,
                            HandleKind.MethodDefinition => (EntityHandle)image.Reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
                            _ => default
                        };
                        if (owner.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference) ||
                            signatures.ReadHandle(owner, default) is not Named name) continue;
                        switch (name.Type.FullName)
                        {
                            case "UnityEngine.SerializeField": visible = true; break;
                            case "UnityEngine.SerializeReference": visible = true; unsupported = true; break;
                            case "System.Runtime.CompilerServices.FixedBufferAttribute": unsupported = true; break;
                            case "System.Runtime.CompilerServices.CompilerGeneratedAttribute": generated = true; break;
                            case "System.NonSerializedAttribute": generated = true; break;
                        }
                    }
                    if (!visible || generated) continue;
                    if (unsupported) throw new InvalidDataException("Unity managed reference or fixed buffer layout is unsupported.");
                    string fieldName = image.ReadName(field.Name);
                    if (fieldName.Length == 0) throw new InvalidDataException("Unity managed field is unnamed.");
                    Emit(signatures.ReadField(field, arguments), level, fieldName, depth + 1, element: false);
                }
            }
            finally { activeTypes.Remove((image, handle)); }
        }

        private static bool IsTerminalBase(TypeName type, bool root) => type.FullName switch
        {
            "UnityEngine.MonoBehaviour" or "UnityEngine.ScriptableObject" => root,
            "System.Object" or "System.ValueType" => !root,
            _ => false
        };

        private bool Emit(Signature signature, int level, string name, int depth, bool element)
        {
            Visit(depth);
            if (signature is Primitive scalar) return EmitPrimitive(scalar.Code, level, name, element);
            if (signature is Vector vector) return !element && EmitVector(vector.Element, level, name, depth);
            if (signature is not Named named) return false;

            string fullName = named.Type.FullName;
            if (fullName == "System.Collections.Generic.List`1" && !named.Arguments.IsDefault && named.Arguments.Length == 1)
                return !element && EmitVector(named.Arguments[0], level, name, depth);
            if (named.Type.Namespace == "System" || named.Type.Namespace.StartsWith("System.", StringComparison.Ordinal)) return false;
            if (AddUnityValue(fullName, level, name)) return true;
            if (fullName is "UnityEngine.AnimationCurve" or "UnityEngine.Gradient" or "UnityEngine.GUIStyle" or
                "UnityEngine.RectOffset" or "UnityEngine.PropertyName")
                throw new InvalidDataException("Unity managed native value layout is unsupported.");

            if (IsUnityObject(named.Type, depth))
            {
                string type = named.Type.Name;
                AddPointer(level, type[(type.LastIndexOf('+') + 1)..], name);
                return true;
            }
            var (image, handle) = Definition(named.Type);
            var definition = image.Reader.GetTypeDefinition(handle);
            var signatures = new SignatureReader(image);
            if (signatures.ReadHandle(definition.BaseType, named.Arguments) is Named { Type.FullName: "System.Enum" })
            {
                foreach (var value in definition.GetFields())
                {
                    Visit(depth);
                    var field = image.Reader.GetFieldDefinition(value);
                    if (image.ReadName(field.Name) != "value__") continue;
                    return signatures.ReadField(field, default) is Primitive underlying &&
                        underlying.Code is PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte or PrimitiveTypeCode.Int16 or
                            PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 &&
                        EmitPrimitive(underlying.Code, level, name, element);
                }
                throw new InvalidDataException("Unity managed enum lacks an underlying field.");
            }
            if ((definition.Attributes & Serializable) == 0 ||
                (definition.Attributes & (TypeAttributes.Interface | TypeAttributes.Abstract)) != 0) return false;
            if (definition.GetGenericParameters().Count != 0 && (format < 22 || named.Arguments.IsDefaultOrEmpty)) return false;
            int open = fields.Count;
            Add(level, named.Type.Name, name);
            AppendFields(image, handle, named.Arguments, level + 1, depth + 1, root: false);
            if (fields.Count == open + 1) fields[open] = fields[open] with { Size = 0 };
            return true;
        }

        private bool IsUnityObject(TypeName type, int depth)
        {
            Visit(depth);
            if (type.FullName is "UnityEngine.Object" or "UnityEngine.ScriptableObject" or "UnityEngine.MonoBehaviour") return true;
            if (type.Namespace == "System" || type.Namespace.StartsWith("System.", StringComparison.Ordinal)) return false;
            var (image, handle) = Definition(type);
            var definition = image.Reader.GetTypeDefinition(handle);
            var parent = new SignatureReader(image).ReadHandle(definition.BaseType, default) as Named;
            return parent != null && IsUnityObject(parent.Type, depth + 1);
        }

        private (ManagedImage Image, TypeDefinitionHandle Handle) Definition(TypeName type)
        {
            var image = catalog.OpenAssembly(directory, type.Assembly);
            if (image == null || !image.Types.TryGetValue(type.FullName, out var definition))
                throw new InvalidDataException("Unity managed field or base definition is unavailable.");
            return (image, definition);
        }

        private bool EmitVector(Signature member, int level, string name, int depth)
        {
            int first = fields.Count;
            Add(level, "vector", name);
            Add(level + 1, "Array", "Array", flags: Align);
            Add(level + 2, "int", "size", 4);
            if (Emit(member, level + 2, "data", depth + 1, element: true)) return true;
            fields.RemoveRange(first, fields.Count - first);
            return false;
        }

        private bool EmitPrimitive(PrimitiveTypeCode type, int level, string name, bool element)
        {
            if (type == PrimitiveTypeCode.String)
            {
                AddString(level, name);
                return true;
            }
            var (unity, size) = type switch
            {
                PrimitiveTypeCode.Boolean => ("bool", 1), PrimitiveTypeCode.Byte => ("UInt8", 1),
                PrimitiveTypeCode.SByte => ("SInt8", 1), PrimitiveTypeCode.Int16 => ("SInt16", 2),
                PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.Char => ("UInt16", 2),
                PrimitiveTypeCode.Int32 => ("SInt32", 4), PrimitiveTypeCode.UInt32 => ("UInt32", 4),
                PrimitiveTypeCode.Int64 => ("SInt64", 8), PrimitiveTypeCode.UInt64 => ("UInt64", 8),
                PrimitiveTypeCode.Single => ("float", 4), PrimitiveTypeCode.Double => ("double", 8),
                _ => (null, 0)
            };
            if (unity == null) return false;
            // Unity aligns narrow scalar fields individually and packs primitive array elements.
            Add(level, unity, name, size, !element && size < 4 ? Align : 0);
            return true;
        }

        private bool AddUnityValue(string type, int level, string name)
        {
            switch (type)
            {
                case "UnityEngine.Vector2": AddComponents("Vector2f", "float", "x y"); return true;
                case "UnityEngine.Vector3": AddComponents("Vector3f", "float", "x y z"); return true;
                case "UnityEngine.Vector4": AddComponents("Vector4f", "float", "x y z w"); return true;
                case "UnityEngine.Quaternion": AddComponents("Quaternionf", "float", "x y z w"); return true;
                case "UnityEngine.Color": AddComponents("ColorRGBA", "float", "r g b a"); return true;
                case "UnityEngine.Color32": AddComponents("ColorRGBA", "UInt32", "rgba"); return true;
                case "UnityEngine.Rect": AddComponents("Rectf", "float", "x y width height"); return true;
                case "UnityEngine.Vector2Int": AddComponents("Vector2Int", "SInt32", "x y"); return true;
                case "UnityEngine.Vector3Int": AddComponents("Vector3Int", "SInt32", "x y z"); return true;
                case "UnityEngine.RectInt": AddComponents("RectInt", "SInt32", "x y width height"); return true;
                case "UnityEngine.LayerMask": AddComponents("LayerMask", "UInt32", "m_Bits"); return true;
                case "UnityEngine.Matrix4x4": AddComponents("Matrix4x4f", "float", "e00 e01 e02 e03 e10 e11 e12 e13 e20 e21 e22 e23 e30 e31 e32 e33"); return true;
                case "UnityEngine.Bounds":
                    Add(level, "AABB", name, 24);
                    AddUnityValue("UnityEngine.Vector3", level + 1, "m_Center");
                    AddUnityValue("UnityEngine.Vector3", level + 1, "m_Extent");
                    return true;
                default: return false;
            }

            void AddComponents(string unity, string primitive, string names)
            {
                string[] components = names.Split(' ');
                Add(level, unity, name, components.Length * 4);
                foreach (string component in components) Add(level + 1, primitive, component, 4);
            }
        }

        private void AddPointer(int level, string type, string name)
        {
            bool wide = format >= 14;
            Add(level, $"PPtr<{type}>", name, wide ? 12 : 8);
            Add(level + 1, "int", "m_FileID", 4);
            Add(level + 1, wide ? "SInt64" : "int", "m_PathID", wide ? 8 : 4);
        }

        private void AddString(int level, string name)
        {
            Add(level, "string", name);
            Add(level + 1, "Array", "Array", flags: Align);
            Add(level + 2, "int", "size", 4);
            Add(level + 2, "char", "data", 1);
        }

        private void Add(int level, string type, string name, int size = -1, int flags = 0)
        {
            if (fields.Count >= MaxNodes || level >= 49 || type.Length > 1024 || name.Length > 1024)
                throw new InvalidDataException("Unity managed type tree limit exceeded.");
            fields.Add(new(level, type, name, size, flags));
        }

        private void Visit(int depth)
        {
            catalog.cancellation.ThrowIfCancellationRequested();
            if (depth >= MaxTypeDepth || visitsRemaining-- <= 0) throw new InvalidDataException("Unity managed type traversal limit exceeded.");
        }
    }
}
