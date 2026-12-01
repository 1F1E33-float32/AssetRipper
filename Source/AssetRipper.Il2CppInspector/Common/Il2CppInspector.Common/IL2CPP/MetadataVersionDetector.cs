using System.Buffers.Binary;
using System.Collections.Immutable;
using AssetRipper.Il2CppInspector.Next;
using AssetRipper.Il2CppInspector.Next.Metadata;
using AssetRipper.Il2CppInspector.VersionedSerialization;

namespace AssetRipper.Il2CppInspector;

internal static partial class MetadataVersionDetector
{
	private static readonly StructVersion[] SupportedHeaderVersions =
	[
		new(16),
		MetadataVersions.V180,
		MetadataVersions.V190,
		new(20),
		MetadataVersions.V210,
		MetadataVersions.V220,
		new(23),
		MetadataVersions.V240,
		MetadataVersions.V242,
		MetadataVersions.V270,
		MetadataVersions.V290,
		MetadataVersions.V310,
		MetadataVersions.V390,
		MetadataVersions.V1060,
		new(107),
		MetadataVersions.V1080,
	];

	// Derive candidates from the shipped final/patch layouts, including both header lengths used by metadata 24.
	private static readonly (int Version, int HeaderSize)[] Layouts = SupportedHeaderVersions
		.Select(static version => (version.Major, Il2CppGlobalMetadataHeader.StructSize(version)))
		.Distinct()
		.OrderBy(static layout => layout.Major)
		.ToArray();

	private readonly record struct VersionMatch(int Version, Metadata Metadata, (Il2CppBinary Binary, StructVersion ImageVersion)[] Binaries);

	internal static bool HasKnownHeaderSize(int headerSize) => Layouts.Any(layout => layout.HeaderSize == headerSize);

	internal static ImmutableArray<int> Detect(Stream binary, ReadOnlySpan<byte> metadata, LoadOptions? options)
	{
		if (!binary.CanRead || !binary.CanSeek)
			throw new ArgumentException("Metadata version detection requires a readable, seekable binary stream.", nameof(binary));
		CancellationToken cancellation = options?.CancellationToken ?? default;
		long position = binary.Position;
		List<(int Version, Metadata Metadata)> candidates = ParseMetadataCandidates(metadata, cancellation);
		if (candidates.Count == 0)
			return [];

		LoadOptions probeOptions = new() { ImageBase = options?.ImageBase ?? 0, CancellationToken = cancellation };
		IFileFormatStream? loaded = null;
		IFileFormatStream[] images = [];
		List<VersionMatch> matches = [];
		try
		{
			loaded = FileFormatStream.Load(binary, probeOptions);
			if (loaded is null)
				return [];
			images = [.. loaded.Images];
			matches = ProbeCandidates(images, candidates, cancellation);
			candidates.Clear();
			return [.. matches.Select(static match => match.Version)];
		}
		catch (Exception ex) when (loaded is null && IsTrialException(ex))
		{
			cancellation.ThrowIfCancellationRequested();
			return [];
		}
		finally
		{
			foreach ((_, Metadata candidate) in candidates)
				candidate?.Dispose();
			foreach (VersionMatch match in matches)
				match.Metadata.Dispose();
			DisposeImages(loaded, images);
			binary.Position = position;
		}
	}

	internal static ImmutableArray<int> Detect(IFileFormatStream binary, ReadOnlySpan<byte> metadata, LoadOptions? options)
	{
		ArgumentNullException.ThrowIfNull(binary);
		CancellationToken cancellation = options?.CancellationToken ?? default;
		List<(int Version, Metadata Metadata)> candidates = ParseMetadataCandidates(metadata, cancellation);
		if (candidates.Count == 0)
			return [];

		StructVersion savedVersion = binary.Version;
		long savedPosition = binary.Position;
		IFileFormatStream[] images = [];
		List<VersionMatch> matches = [];
		try
		{
			images = [.. binary.Images];
			matches = ProbeCandidates(images, candidates, cancellation);
			candidates.Clear();
			return [.. matches.Select(static match => match.Version)];
		}
		finally
		{
			foreach ((_, Metadata candidate) in candidates)
				candidate?.Dispose();
			foreach (VersionMatch match in matches)
				match.Metadata.Dispose();
			foreach (IFileFormatStream image in images.Distinct())
				if (!ReferenceEquals(image, binary))
					((IDisposable)image).Dispose();
			binary.Version = savedVersion;
			binary.Position = savedPosition;
		}
	}

	internal static List<Il2CppInspector> Load(
		Stream binary,
		ReadOnlySpan<byte> metadata,
		int preferredVersion,
		LoadOptions? options,
		EventHandler<string>? status,
		object? statusSender = null
	)
	{
		if (!binary.CanRead || !binary.CanSeek)
			throw new ArgumentException("Metadata version detection requires a readable, seekable binary stream.", nameof(binary));
		CancellationToken cancellation = options?.CancellationToken ?? default;
		List<(int Version, Metadata Metadata)> candidates = ParseMetadataCandidates(metadata, cancellation);
		if (candidates.Count == 0)
			throw new InvalidDataException("No supported metadata version matches the metadata and binary.");

		IFileFormatStream? loaded = null;
		IFileFormatStream[] images = [];
		List<VersionMatch> matches = [];
		Metadata? winnerMetadata = null;
		List<Il2CppInspector> results = [];
		try
		{
			binary.Position = 0;
			loaded = FileFormatStream.Load(binary, options, status) ?? throw new NotSupportedException("The IL2CPP binary format is unsupported.");
			images = [.. loaded.Images];

			status?.Invoke(statusSender, "Detecting metadata version");
			matches = ProbeCandidates(images, candidates, cancellation);
			candidates.Clear();

			VersionMatch winner;
			if (matches.Count == 0)
				throw new InvalidDataException("No supported metadata version matches the metadata and binary.");
			if (matches.Count == 1)
				winner = matches[0];
			else if (matches.FindIndex(match => match.Version == preferredVersion) is int preferred && preferred >= 0)
				winner = matches[preferred];
			else
				throw new NotSupportedException(
					$"Metadata version is ambiguous; matching versions: {string.Join(", ", matches.Select(static match => match.Version))}."
				);

			winnerMetadata = winner.Metadata;
			foreach (VersionMatch match in matches)
				if (!ReferenceEquals(match.Metadata, winnerMetadata))
					match.Metadata.Dispose();
			matches.Clear();

			status?.Invoke(statusSender, $"Detected metadata version {winner.Version}");
			foreach ((Il2CppBinary native, StructVersion imageVersion) in winner.Binaries)
			{
				cancellation.ThrowIfCancellationRequested();
				native.Image.Version = imageVersion;
				results.Add(new Il2CppInspector(native, winnerMetadata));
			}

			if (results.All(result => !ReferenceEquals(result.BinaryImage, loaded)))
				((IDisposable)loaded).Dispose();
			return results;
		}
		catch
		{
			foreach ((_, Metadata candidate) in candidates)
				candidate?.Dispose();
			foreach (VersionMatch match in matches)
				match.Metadata.Dispose();
			winnerMetadata?.Dispose();
			DisposeImages(loaded, images);
			throw;
		}
	}

	private static List<(int Version, Metadata Metadata)> ParseMetadataCandidates(ReadOnlySpan<byte> metadata, CancellationToken cancellation)
	{
		if (metadata.Length < 12 || ReadInt(metadata, 0) != Il2CppGlobalMetadataHeader.ExpectedSanity)
			throw new InvalidDataException("Metadata version detection requires an intact global-metadata.dat header with sanity 0xFAB11BAF.");

		cancellation.ThrowIfCancellationRequested();
		int headerSize = ReadInt(metadata, 8);
		(int Version, int HeaderSize)[] layouts = [.. Layouts.Where(layout => layout.HeaderSize == headerSize)];
		if (layouts.Length == 0)
			return [];

		byte[] copy = metadata.ToArray();
		List<(int Version, Metadata Metadata)> candidates = [];
		try
		{
			foreach ((int Version, int HeaderSize) layout in layouts)
			{
				cancellation.ThrowIfCancellationRequested();
				if (!ValidateSections(metadata, layout.Version, headerSize))
					continue;
				BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(4), layout.Version);
				Metadata? candidate = null;
				try
				{
					using AnalysisLog log = new(cancellation);
					using MemoryStream input = new(copy, writable: false);
					candidate = Metadata.FromStream(input, cancellationToken: cancellation);
					if (!ValidateMetadata(candidate))
						throw new InvalidDataException("Metadata record sizes, indices or ownership ranges do not match.");
					candidates.Add((layout.Version, candidate));
					candidate = null;
				}
				catch (Exception ex) when (IsTrialException(ex))
				{
					candidate?.Dispose();
					cancellation.ThrowIfCancellationRequested();
				}
				catch
				{
					candidate?.Dispose();
					throw;
				}
			}
			return candidates;
		}
		catch
		{
			foreach ((_, Metadata candidate) in candidates)
				candidate.Dispose();
			throw;
		}
	}

	private static List<VersionMatch> ProbeCandidates(
		IFileFormatStream[] images,
		List<(int Version, Metadata Metadata)> candidates,
		CancellationToken cancellation
	)
	{
		List<VersionMatch> matches = [];
		try
		{
			for (int i = 0; i < candidates.Count; i++)
			{
				cancellation.ThrowIfCancellationRequested();
				(int version, Metadata candidate) = candidates[i];
				candidates[i] = default;
				bool keep = false;
				try
				{
					using AnalysisLog log = new(cancellation);
					if (images.Length == 0)
						continue;
					(Il2CppBinary Binary, StructVersion ImageVersion)[] decodedImages = new (Il2CppBinary, StructVersion)[images.Length];
					bool valid = true;
					for (int j = 0; j < images.Length; j++)
					{
						cancellation.ThrowIfCancellationRequested();
						Il2CppBinary? decoded = Il2CppBinary.LoadForMetadataVersionDetection(images[j], candidate);
						if (decoded is null || !ValidateBinary(candidate, decoded))
						{
							valid = false;
							break;
						}
						decodedImages[j] = (decoded, decoded.Image.Version);
					}
					if (valid)
					{
						matches.Add(new(version, candidate, decodedImages));
						keep = true;
					}
				}
				catch (Exception ex) when (IsTrialException(ex))
				{
					cancellation.ThrowIfCancellationRequested();
				}
				finally
				{
					if (!keep)
						candidate.Dispose();
				}
			}
			return matches;
		}
		catch
		{
			foreach ((_, Metadata candidate) in candidates)
				candidate?.Dispose();
			foreach (VersionMatch match in matches)
				match.Metadata.Dispose();
			throw;
		}
	}

	private static void DisposeImages(IFileFormatStream? loaded, IFileFormatStream[] images)
	{
		foreach (IFileFormatStream image in images.Distinct())
			if (!ReferenceEquals(image, loaded))
				((IDisposable)image).Dispose();
		((IDisposable?)loaded)?.Dispose();
	}

	private static bool IsTrialException(Exception ex) =>
		ex
			is InvalidDataException
				or EndOfStreamException
				or NotSupportedException
				or InvalidOperationException
				or ArgumentException
				or IndexOutOfRangeException
				or KeyNotFoundException
				or OverflowException
				or FormatException;

	private static int ReadInt(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);

	private static bool ValidateSections(ReadOnlySpan<byte> bytes, int version, int headerSize)
	{
		if (headerSize > bytes.Length)
			return false;
		int stride = version >= 39 ? 12 : 8;
		List<(int Start, int End)> ranges = [];
		for (int field = 8; field < headerSize; field += stride)
		{
			int start = ReadInt(bytes, field);
			int size = ReadInt(bytes, field + 4);
			if (start < 0 || size < 0 || (long)start + size > bytes.Length || (size != 0 && start < headerSize))
				return false;
			if (stride == 12)
			{
				int count = ReadInt(bytes, field + 8);
				if (count < 0 || count > size || (count == 0) != (size == 0))
					return false;
			}
			if (size != 0)
				ranges.Add((start, start + size));
		}
		ranges.Sort(static (a, b) => a.Start.CompareTo(b.Start));
		if (ranges.Zip(ranges.Skip(1)).Any(static pair => pair.First.End > pair.Second.Start))
			return false;

		// Check literal lengths before the stock reader allocates strings from them.
		int literalsOffset = ReadInt(bytes, 8);
		int literalsSize = ReadInt(bytes, 12);
		int literalDataSize = ReadInt(bytes, 8 + stride + 4);
		int literalWidth = version >= 39 ? 4 : 8;
		if (literalsSize % literalWidth != 0 || (version >= 39 && literalsSize == 0))
			return false;
		int previous = 0;
		for (int i = 0; i < literalsSize; i += literalWidth)
		{
			int length = version >= 39 ? 0 : ReadInt(bytes, literalsOffset + i);
			int start = ReadInt(bytes, literalsOffset + i + (version >= 39 ? 0 : 4));
			if (length < 0 || start < 0 || (long)start + length > literalDataSize || (version >= 39 && start < previous))
				return false;
			previous = start;
		}
		int stringsOffset = ReadInt(bytes, 8 + stride * 2);
		int stringsSize = ReadInt(bytes, 12 + stride * 2);
		return stringsSize > 0 && bytes[stringsOffset + stringsSize - 1] == 0;
	}
}
