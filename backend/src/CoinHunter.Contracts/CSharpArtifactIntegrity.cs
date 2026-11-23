using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace CoinHunter.Contracts;

// Inspect metadata without loading or invoking submitted assemblies.
public static class CSharpArtifactIntegrity
{
    public static void Validate(CSharpArtifactManifest manifest,Stream dll)
    {
        if(manifest.Schema!=2||manifest.SourceMap is null||manifest.Inspection is null||!CSharpProfiles.Known(manifest.Toolchain.Profile)||
            manifest.Inspection.Profile!=manifest.Toolchain.Profile||manifest.Inspection.Version!=CSharpProfiles.InspectionVersion||!manifest.Inspection.CanPrepare)
            throw new InvalidDataException("Missing artifact origin/policy binding.");
        manifest.SourceMap.Validate(manifest.SourceHash,manifest.GuardSites);
        using var pe=new PEReader(dll,PEStreamOptions.LeaveOpen);
        var metadata=pe.GetMetadataReader();var bindings=new Dictionary<string,string>();
        foreach(var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute=metadata.GetCustomAttribute(handle);
            if(attribute.Constructor.Kind!=HandleKind.MemberReference)continue;
            var constructor=metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if(constructor.Parent.Kind!=HandleKind.TypeReference)continue;
            var type=metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent);
            if(metadata.GetString(type.Namespace)!="System.Reflection"||metadata.GetString(type.Name)!="AssemblyMetadataAttribute")continue;
            var blob=metadata.GetBlobReader(attribute.Value);if(blob.ReadUInt16()!=1)throw new InvalidDataException("Invalid assembly binding.");
            var key=blob.ReadSerializedString();var value=blob.ReadSerializedString();
            if(key is null||value is null||!bindings.TryAdd(key,value))throw new InvalidDataException("Invalid assembly binding.");
        }
        if(bindings.GetValueOrDefault("coinhunter.source")!=manifest.SourceHash||bindings.GetValueOrDefault("coinhunter.mapping")!=manifest.SourceMap.Digest()||bindings.GetValueOrDefault("coinhunter.profile")!=manifest.Toolchain.Profile||bindings.GetValueOrDefault("coinhunter.inspection")!=CSharpArtifactKeys.Hash(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(manifest.Inspection)))
            throw new InvalidDataException("Assembly source/map/profile binding mismatch.");
    }
}
