namespace BlueBox.Core;

internal static partial class Xp3CxGarbroProfiles
{
    private static Xp3ClassicKind ClassicKind(string name) => name.StartsWith(KiriKiri, StringComparison.Ordinal)
        ? Xp3ClassicProfile.KindFor(name[KiriKiri.Length..]) : Xp3ClassicKind.Unknown;

    private static Xp3ClassicProfile? ReadClassicProfile(NrbfReader reader, ClassNode profile, string title, Xp3ClassicKind kind)
    {
        if (!reader.HasLibrary(profile, "ArcFormats") || !Xp3CxCatalog.ValidTitle(title)) return null;
        try
        {
            var parameters = new Xp3ClassicParameters
            {
                Kind = kind,
                Titles = [title],
                ObfuscatedIndex = Boolean(profile, "ICrypt+<ObfuscatedIndex>k__BackingField"),
                StartupTjsNotEncrypted = Boolean(profile, "ICrypt+<StartupTjsNotEncrypted>k__BackingField")
            };
            if (Xp3ClassicProfile.IsParameterized(kind))
                return Xp3ClassicProfile.Create(ReadClassicParameterized(reader, profile, parameters));
            if (parameters.HasCompanionParameters)
                return Xp3ClassicProfile.Create(ReadClassicCompanion(reader, profile, parameters));
            return Xp3ClassicProfile.Create(parameters);
        }
        catch (Exception error) when (error is InvalidDataException or OverflowException)
        {
            return null;
        }
    }
}
