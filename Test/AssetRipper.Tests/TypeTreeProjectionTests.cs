using System.Buffers.Binary;
using AssetRipper.Assets;
using AssetRipper.Assets.Bundles;
using AssetRipper.Assets.Collections;
using AssetRipper.Assets.Metadata;
using AssetRipper.Import.AssetCreation;
using AssetRipper.Import.Structure.Assembly.Managers;
using AssetRipper.IO.Files;
using AssetRipper.IO.Files.SerializedFiles;
using AssetRipper.IO.Files.SerializedFiles.Parser;
using AssetRipper.IO.Files.SerializedFiles.Parser.TypeTrees;
using AssetRipper.SourceGenerated.Classes.ClassID_43;
using AssetRipper.SourceGenerated.Classes.ClassID_83;

namespace AssetRipper.Tests;

public sealed class TypeTreeProjectionTests
{
	[Test]
	[Arguments(short.MinValue)]
	[Arguments((short)-1)]
	[Arguments(short.MaxValue)]
	public async Task WidensSignedIntegersWithoutLosingTheirSign(short frequency)
	{
		TypeTree tree = new();
		tree.Nodes.Add(new("AudioClip", "Base", 0, false));
		tree.Nodes.Add(new("SInt16", "m_Frequency", 1, false));
		byte[] data = new byte[2];
		BinaryPrimitives.WriteInt16LittleEndian(data, frequency);
		IAudioClip clip = (IAudioClip)Project(83, tree, data);
		await Assert.That(clip.Frequency).IsEqualTo(frequency);
	}

	[Test]
	public async Task WidensByteArraysElementByElement()
	{
		TypeTree tree = new();
		tree.Nodes.Add(new("Mesh", "Base", 0, false));
		tree.Nodes.Add(new("vector", "m_BoneNameHashes", 1, true));
		tree.Nodes.Add(new("Array", "Array", 2, true));
		tree.Nodes.Add(new("int", "size", 3, false));
		tree.Nodes.Add(new("UInt8", "data", 3, false));
		IMesh mesh = (IMesh)Project(43, tree, [3, 0, 0, 0, 0, 128, 255, 0]);
		await Assert.That(mesh.BoneNameHashes is { } hashes && hashes.SequenceEqual(new uint[] { 0, 128, 255 })).IsTrue();
	}

	[Test]
	public async Task KeepsSourceFieldsWhenNarrowingWouldLoseData()
	{
		TypeTree tree = new();
		tree.Nodes.Add(new("AudioClip", "Base", 0, false));
		tree.Nodes.Add(new("SInt64", "m_Frequency", 1, false));
		byte[] data = new byte[8];
		BinaryPrimitives.WriteInt64LittleEndian(data, long.MaxValue);
		TypeTreeObject source = (TypeTreeObject)Project(83, tree, data);
		await Assert.That(source.ReleaseFields.Fields[0].AsInt64).IsEqualTo(long.MaxValue);
	}

	private static IUnityObjectBase Project(int classId, TypeTree tree, byte[] data)
	{
		using GameBundle bundle = new();
		ProcessedAssetCollection collection = bundle.AddNewProcessedCollection("projection", new(2022, 3, 43));
		collection.SetLayout(new(2022, 3, 43), BuildTarget.StandaloneWin64Player, TransferInstructionFlags.SerializeGameRelease);
		using BaseManager manager = new(static _ => { });
		GameAssetFactory factory = new(manager);
		ObjectInfo item = new(new SerializedType { TypeID = classId }) { ObjectData = data, SourceTypeTree = tree };
		return factory.ReadAsset(new AssetInfo(collection, 1, classId), item, []) ?? throw new InvalidDataException("Projection produced no asset.");
	}
}
