using System.Collections.Immutable;
using AssetRipper.Il2CppInspector.Reflection;

namespace AssetRipper.Il2CppInspector.Plugins;

public abstract class GamePlugin
{
	public abstract string GameId { get; }

	/// <summary>Whether automatic plugin discovery considers this plugin when LoadOptions.Game is not specified.</summary>
	public virtual bool AutoDetect => true;
	public virtual string? StartupMetadataFileName => null;

	/// <summary>
	/// Detects final/patch metadata header versions using a normalized metadata file and its binary.
	/// Ignores the existing version word, preserves both inputs and the binary stream position, and returns
	/// all validated candidates in ascending order.
	/// </summary>
	protected static ImmutableArray<int> DetectMetadataVersions(Stream binary, ReadOnlySpan<byte> metadata, LoadOptions? options = null) =>
		MetadataVersionDetector.Detect(binary, metadata, options);

	/// <summary>
	/// Detects final/patch metadata header versions using an already-loaded binary image, avoiding reloading
	/// or reprocessing relocations while preserving the image's version and stream position.
	/// </summary>
	protected static ImmutableArray<int> DetectMetadataVersions(IFileFormatStream binary, ReadOnlySpan<byte> metadata, LoadOptions? options = null) =>
		MetadataVersionDetector.Detect(binary, metadata, options);

	public abstract bool Matches(ReadOnlySpan<byte> metadata);

	/// <summary>Matches a borrowed binary stream when metadata is embedded in the image.</summary>
	public virtual bool Matches(Stream binary, ReadOnlySpan<byte> metadata) => Matches(metadata);

	public abstract Il2CppInspector Load(Stream binary, byte[] metadata, byte[]? startupMetadata, LoadOptions options, EventHandler<string>? status);

	internal virtual List<Il2CppInspector> LoadAll(
		Stream binary,
		byte[] metadata,
		byte[]? startupMetadata,
		LoadOptions options,
		EventHandler<string>? status
	) => [Load(binary, metadata, startupMetadata, options, status)];

	public virtual IGameTypeLayouts CreateTypeLayouts(TypeModel model) =>
		throw new NotSupportedException($"{GameId} uses the stock IL2CPP pipeline.");
}
