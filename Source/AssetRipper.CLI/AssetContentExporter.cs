using System.Globalization;
using AssetRipper.Assets;
using AssetRipper.Export.Configuration;
using AssetRipper.Export.Modules.Audio;
using AssetRipper.Export.Modules.Models;
using AssetRipper.Export.Modules.Textures;
using AssetRipper.Export.PrimaryContent;
using AssetRipper.Export.PrimaryContent.Models;
using AssetRipper.Export.UnityProjects.Scripts;
using AssetRipper.Export.UnityProjects.Shaders;
using AssetRipper.Import.AssetCreation;
using AssetRipper.Import.Logging;
using AssetRipper.IO.Files;
using AssetRipper.IO.Files.ResourceFiles;
using AssetRipper.Processing.Prefabs;
using AssetRipper.Processing.Textures;
using AssetRipper.SourceGenerated;
using AssetRipper.SourceGenerated.Classes.ClassID_115;
using AssetRipper.SourceGenerated.Classes.ClassID_128;
using AssetRipper.SourceGenerated.Classes.ClassID_152;
using AssetRipper.SourceGenerated.Classes.ClassID_156;
using AssetRipper.SourceGenerated.Classes.ClassID_189;
using AssetRipper.SourceGenerated.Classes.ClassID_213;
using AssetRipper.SourceGenerated.Classes.ClassID_329;
using AssetRipper.SourceGenerated.Classes.ClassID_43;
using AssetRipper.SourceGenerated.Classes.ClassID_48;
using AssetRipper.SourceGenerated.Classes.ClassID_49;
using AssetRipper.SourceGenerated.Classes.ClassID_83;
using AssetRipper.SourceGenerated.Extensions;
using SharpGLTF.Scenes;

namespace AssetRipper.CLI;

internal static class AssetContentExporter
{
	private static readonly JsonContentExtractor JsonExtractor = new();

	public static string GetDefaultFileName(IUnityObjectBase asset)
	{
		string rawName = asset is IMonoScript script && !string.IsNullOrWhiteSpace(script.ClassName_R) ? script.ClassName_R : asset.GetBestName();
		string baseName = string.IsNullOrWhiteSpace(rawName)
			? $"{asset.ClassName}_{asset.PathID}"
			: FileSystem.FixInvalidFileNameCharacters(rawName.Trim());
		if (string.IsNullOrWhiteSpace(baseName))
		{
			baseName = $"{asset.ClassName}_{asset.PathID}";
		}

		string extension = GetNominalExtension(asset);
		return AppendExtensionIfNeeded(baseName, extension);
	}

	public static string GetUnmappedFileName(int classId, long pathId)
	{
		ClassIDType classType = (ClassIDType)classId;
		string className = Enum.IsDefined(classType) ? classType.ToString() : $"Class_{classId}";
		string extension = classType switch
		{
			ClassIDType.Texture2D
			or ClassIDType.Cubemap
			or ClassIDType.Texture2DArray
			or ClassIDType.CubemapArray
			or ClassIDType.Texture3D
			or ClassIDType.ImageTexture
			or ClassIDType.Sprite
			or ClassIDType.TerrainData => "png",
			ClassIDType.AudioClip => "wav",
			ClassIDType.Mesh => "glb",
			ClassIDType.TextAsset => "txt",
			ClassIDType.Shader => "shader",
			ClassIDType.MonoScript => "cs",
			ClassIDType.Font => "ttf",
			ClassIDType.MovieTexture => "ogv",
			ClassIDType.VideoClip_327 or ClassIDType.VideoClip_329 => "mp4",
			_ => "json",
		};
		return $"{className}_{pathId}.{extension}";
	}

	public static void ExportAsset(
		IUnityObjectBase asset,
		string outputDirectory,
		string relativeHintPath,
		OutputPathAllocator allocator,
		FileSystem fileSystem
	)
	{
		if (
			asset is IImageTexture imageTexture
			&& imageTexture.CheckAssetIntegrity()
			&& TextureConverter.TryConvertToBitmap(imageTexture, out DirectBitmap imageBitmap)
		)
		{
			ImageExportFormat format = imageTexture.GetTextureExportFormat(true, ImageExportFormat.Png);
			string ext = imageTexture.GetTextureExtension(true, ImageExportFormat.Png);
			string path = allocator.Allocate(outputDirectory, relativeHintPath, ext);
			CreateParentDirectory(path, fileSystem);
			using Stream stream = fileSystem.File.Create(path);
			imageBitmap.Save(stream, format);
			return;
		}

		if (
			asset is SpriteInformationObject spriteInfo
			&& spriteInfo.Texture.CheckAssetIntegrity()
			&& TextureConverter.TryConvertToBitmap(spriteInfo.Texture, out DirectBitmap spriteInfoBitmap)
		)
		{
			ImageExportFormat format = spriteInfo.Texture.GetTextureExportFormat(true, ImageExportFormat.Png);
			string ext = spriteInfo.Texture.GetTextureExtension(true, ImageExportFormat.Png);
			string path = allocator.Allocate(outputDirectory, relativeHintPath, ext);
			CreateParentDirectory(path, fileSystem);
			using Stream stream = fileSystem.File.Create(path);
			spriteInfoBitmap.Save(stream, format);
			return;
		}

		if (asset is ISprite sprite && SpriteConverter.Supported(sprite) && SpriteConverter.TryConvertToBitmap(sprite, out DirectBitmap spriteBitmap))
		{
			string path = allocator.Allocate(outputDirectory, relativeHintPath, "png");
			CreateParentDirectory(path, fileSystem);
			using Stream stream = fileSystem.File.Create(path);
			spriteBitmap.Save(stream, ImageExportFormat.Png);
			return;
		}

		if (asset is ITerrainData terrainData && terrainData.Heightmap.Heights.Count > 0)
		{
			DirectBitmap terrainBitmap = TerrainHeatmap.GetBitmap(terrainData);
			if (!terrainBitmap.IsEmpty)
			{
				string path = allocator.Allocate(outputDirectory, relativeHintPath, "png");
				CreateParentDirectory(path, fileSystem);
				using Stream stream = fileSystem.File.Create(path);
				terrainBitmap.Save(stream, ImageExportFormat.Png);
				return;
			}
		}

		if (asset is IAudioClip audioClip)
		{
			if (AudioClipDecoder.TryDecode(audioClip, out byte[]? audioData, out string? audioExt, out string? decodeError) && audioData.Length > 0)
			{
				string path = allocator.Allocate(outputDirectory, relativeHintPath, audioExt);
				CreateParentDirectory(path, fileSystem);
				fileSystem.File.WriteAllBytes(path, audioData);
				return;
			}
			if (!string.IsNullOrEmpty(decodeError))
			{
				Logger.Warning(LogCategory.Export, decodeError);
			}
		}

		if (asset is IMesh mesh && mesh.IsSet())
		{
			string path = allocator.Allocate(outputDirectory, relativeHintPath, "glb");
			CreateParentDirectory(path, fileSystem);
			SceneBuilder sceneBuilder = GlbMeshBuilder.Build(mesh);
			using Stream stream = fileSystem.File.Create(path);
			if (GlbWriter.TryWrite(sceneBuilder, stream, out string? glbError))
			{
				return;
			}
			Logger.Warning(LogCategory.Export, $"GLB export failed for '{asset.GetBestName()}': {glbError}");
		}

		if (asset is PrefabHierarchyObject prefabHierarchy)
		{
			string path = allocator.Allocate(outputDirectory, relativeHintPath, "glb");
			CreateParentDirectory(path, fileSystem);
			if (GlbModelExporter.ExportModel(prefabHierarchy.Assets, path, false, fileSystem))
			{
				return;
			}
		}

		if (asset is SceneHierarchyObject sceneHierarchy)
		{
			string path = allocator.Allocate(outputDirectory, relativeHintPath, "glb");
			CreateParentDirectory(path, fileSystem);
			if (GlbModelExporter.ExportModel(sceneHierarchy.Assets, path, true, fileSystem))
			{
				return;
			}
		}

		if (asset is ITextAsset textAsset)
		{
			string existingExt = Path.GetExtension(relativeHintPath).TrimStart('.');
			string ext = !string.IsNullOrEmpty(existingExt) ? existingExt : (textAsset.GetBestExtension() ?? "txt");
			string path = allocator.Allocate(outputDirectory, relativeHintPath, ext);
			CreateParentDirectory(path, fileSystem);
			fileSystem.File.WriteAllBytes(path, textAsset.Script_C49.Data);
			return;
		}

		if (asset is IShader shader)
		{
			string content = shader.Has_Script() && !shader.Script.IsEmpty ? shader.Script : DumpShaderText(shader);
			string path = allocator.Allocate(outputDirectory, relativeHintPath, "shader");
			CreateParentDirectory(path, fileSystem);
			fileSystem.File.WriteAllText(path, content);
			return;
		}

		if (asset is IMonoScript monoScript)
		{
			string path = allocator.Allocate(outputDirectory, relativeHintPath, "cs");
			CreateParentDirectory(path, fileSystem);
			fileSystem.File.WriteAllText(path, EmptyScript.GetContent(monoScript));
			return;
		}

		if (asset is IFont font && font.FontData is { Length: > 0 })
		{
			string path = allocator.Allocate(outputDirectory, relativeHintPath, font.GetFontExtension());
			CreateParentDirectory(path, fileSystem);
			fileSystem.File.WriteAllBytes(path, font.FontData);
			return;
		}

		if (asset is IMovieTexture movieTexture && movieTexture.Has_MovieData_C152() && movieTexture.MovieData_C152.Length > 0)
		{
			string path = allocator.Allocate(outputDirectory, relativeHintPath, "ogv");
			CreateParentDirectory(path, fileSystem);
			fileSystem.File.WriteAllBytes(path, movieTexture.MovieData_C152);
			return;
		}

		if (asset is IVideoClip videoClip && videoClip.CheckIntegrity() && videoClip.TryGetContent(out byte[]? videoData) && videoData.Length > 0)
		{
			string ext = videoClip.TryGetExtensionFromPath(out string? videoExt) && !string.IsNullOrEmpty(videoExt) ? videoExt : "bin";
			string path = allocator.Allocate(outputDirectory, relativeHintPath, ext);
			CreateParentDirectory(path, fileSystem);
			fileSystem.File.WriteAllBytes(path, videoData);
			return;
		}

		if (asset is RawDataObject rawData && rawData.RawData.Length > 0)
		{
			string path = allocator.Allocate(outputDirectory, relativeHintPath, "dat");
			CreateParentDirectory(path, fileSystem);
			fileSystem.File.WriteAllBytes(path, rawData.RawData);
			return;
		}

		IUnityObjectBase sourceAsset = asset.SourceAsset ?? asset;
		string jsonPath = allocator.Allocate(outputDirectory, relativeHintPath, "json");
		CreateParentDirectory(jsonPath, fileSystem);
		JsonExtractor.Export(sourceAsset, jsonPath, fileSystem);
	}

	public static void ExportResource(
		ResourceFile resource,
		string outputDirectory,
		string relativeHintPath,
		OutputPathAllocator allocator,
		FileSystem fileSystem
	)
	{
		string path = allocator.Allocate(outputDirectory, relativeHintPath, null);
		CreateParentDirectory(path, fileSystem);
		if (resource.Stream.CanSeek)
		{
			resource.Stream.Position = 0;
		}
		using Stream output = fileSystem.File.Create(path);
		resource.Stream.CopyTo(output);
	}

	private static string GetNominalExtension(IUnityObjectBase asset) =>
		asset switch
		{
			IImageTexture texture => texture.GetTextureExtension(true, ImageExportFormat.Png),
			SpriteInformationObject spriteInfo => spriteInfo.Texture.GetTextureExtension(true, ImageExportFormat.Png),
			ISprite => "png",
			ITerrainData => "png",
			IAudioClip clip => clip.Has_Type() ? clip.GetSoundType().ToRawExtension() : "wav",
			IMesh => "glb",
			PrefabHierarchyObject => "glb",
			SceneHierarchyObject => "glb",
			IShader => "shader",
			IMonoScript => "cs",
			ITextAsset textAsset => textAsset.GetBestExtension() ?? "txt",
			IFont font => font.GetFontExtension(),
			IMovieTexture => "ogv",
			IVideoClip videoClip => videoClip.TryGetExtensionFromPath(out string? ext) && !string.IsNullOrEmpty(ext) ? ext : "bin",
			RawDataObject => "dat",
			_ => "json",
		};

	private static string AppendExtensionIfNeeded(string fileName, string extension)
	{
		if (string.IsNullOrEmpty(extension))
		{
			return fileName;
		}
		string suffix = "." + extension;
		return fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? fileName : fileName + suffix;
	}

	private static string DumpShaderText(IShader shader)
	{
		InvariantStringWriter writer = new();
		DummyShaderTextExporter.ExportShader(shader, writer);
		return writer.ToString();
	}

	private static void CreateParentDirectory(string filePath, FileSystem fileSystem)
	{
		string? directory = fileSystem.Path.GetDirectoryName(filePath);
		if (!string.IsNullOrEmpty(directory) && !fileSystem.Directory.Exists(directory))
		{
			fileSystem.Directory.Create(directory);
		}
	}

	private sealed class InvariantStringWriter : StringWriter
	{
		public override IFormatProvider FormatProvider => CultureInfo.InvariantCulture;
	}
}

internal sealed class OutputPathAllocator
{
	private readonly object _gate = new();
	private readonly HashSet<string> _allocated = new(StringComparer.OrdinalIgnoreCase);

	public string Allocate(string outputDirectory, string relativeHintPath, string? targetExtension)
	{
		string[] rawSegments = AssetPathIndex.SplitSegments(relativeHintPath);
		List<string> sanitized = new(rawSegments.Length);
		foreach (string segment in rawSegments)
		{
			if (segment is "." or "..")
			{
				continue;
			}
			string fixedSegment = FileSystem.FixInvalidFileNameCharacters(segment.Trim());
			if (!string.IsNullOrEmpty(fixedSegment))
			{
				sanitized.Add(fixedSegment);
			}
		}

		if (sanitized.Count == 0)
		{
			sanitized.Add("asset");
		}

		string fileName = sanitized[^1];
		if (!string.IsNullOrEmpty(targetExtension))
		{
			string normalizedExt = "." + targetExtension.TrimStart('.');
			string currentExt = Path.GetExtension(fileName);
			if (!currentExt.Equals(normalizedExt, StringComparison.OrdinalIgnoreCase))
			{
				string stem = string.IsNullOrEmpty(currentExt) ? fileName : fileName[..^currentExt.Length];
				fileName = (string.IsNullOrEmpty(stem) ? "asset" : stem) + normalizedExt;
			}
		}

		string directory = outputDirectory;
		for (int i = 0; i < sanitized.Count - 1; i++)
		{
			directory = Path.Combine(directory, sanitized[i]);
		}

		lock (_gate)
		{
			string candidate = Path.Combine(directory, fileName);
			if (_allocated.Add(candidate))
			{
				return candidate;
			}

			string ext = Path.GetExtension(fileName);
			string stem = string.IsNullOrEmpty(ext) ? fileName : fileName[..^ext.Length];
			for (int suffix = 1; ; suffix++)
			{
				candidate = Path.Combine(directory, $"{stem}_{suffix}{ext}");
				if (_allocated.Add(candidate))
				{
					return candidate;
				}
			}
		}
	}
}
