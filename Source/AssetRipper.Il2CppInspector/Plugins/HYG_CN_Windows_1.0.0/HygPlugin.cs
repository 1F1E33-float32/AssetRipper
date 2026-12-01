using AssetRipper.Il2CppInspector.Plugins;
using AssetRipper.Il2CppInspector.Reflection;

namespace AssetRipper.Il2CppInspector.Plugin.HYG;

/// <summary>Loads HYG's MHY version 1 metadata and the Windows x64 runtime.</summary>
public sealed class HygPlugin : GamePlugin
{
	public override string GameId => "HYG_CN_Windows_1.0.0";

	// GlobalMetadata::Initialize (0x180E0ED90) embeds this build's table ranges.
	public override bool Matches(ReadOnlySpan<byte> metadata) =>
		metadata.Length == 69885804 && metadata[..8].SequenceEqual<byte>([0x4D, 0x48, 0x59, 0x01, 0x54, 0xFE, 0x38, 0x2F]);

	public override Il2CppInspector Load(Stream binary, byte[] metadata, byte[]? startupMetadata, LoadOptions options, EventHandler<string>? status)
	{
		PEReader image = PEReader.Load(binary, options, status) ?? throw new InvalidDataException("Unsupported executable file format.");
		try
		{
			status?.Invoke(this, $"Decoding {GameId} metadata");
			HygMetadata adapter = new(image, metadata, this, status ?? (static (_, _) => { }));
			return new Il2CppInspector(adapter.Binary, adapter.Metadata);
		}
		catch
		{
			image.Dispose();
			throw;
		}
	}

	public override IGameTypeLayouts CreateTypeLayouts(TypeModel model)
	{
		if (model.Package.Metadata.GameAdapter is not HygMetadata metadata)
		{
			throw new InvalidDataException("HYG metadata adapter is missing.");
		}
		// GetSharedGenericInst 0x180E3BBE0 maps enums to the eight System.*Enum sharing types.
		return new SharedTypeLayouts(model, metadata.GenericLayoutGroups, true);
	}
}
