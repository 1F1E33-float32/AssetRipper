using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Text;
using AssetRipper.Il2CppInspector.Next;
using AssetRipper.Il2CppInspector.Next.Metadata;
using AssetRipper.Il2CppInspector.Plugins;
using static AssetRipper.Il2CppInspector.MoraxReader;

namespace AssetRipper.Il2CppInspector.Plugin.HYG;

internal sealed partial class HygMetadata : MoraxAdapter
{
	private static readonly FrozenDictionary<ulong, string> KnownNames = MoraxNames.LoadKnownNames(0x288A78574C5BB2A7);
	private readonly byte[] _data;
	private readonly Dictionary<ulong, int> _strings = [];
	internal Metadata Metadata { get; }
	internal Il2CppBinary Binary { get; }
	public override List<MetadataUsage> Usages { get; } = [];
	public override int VTableSlotSize => 16;
	public override int AttributeDataOffset => 0x15B937C;

	internal HygMetadata(IFileFormatStream image, byte[] data, GamePlugin plugin, EventHandler<string> status)
		: base(image, plugin)
	{
		_data = data;
		Metadata = Metadata.CreateForPlugin(data, this, MetadataVersions.V290, status);
		// 0x180E0ED90: 259373 type pointers, 61782 definitions and 534040 methods.
		ulong firstType = image.ReadMappedUInt64(image.ImageBase + 0x2ED3800);
		if (firstType != image.ImageBase + 0x4A1D168 || image.ReadMappedUInt32(firstType + 8) != 0x001E0000)
		{
			throw new NotSupportedException("HYG binary does not match the verified 1.0.0 Windows runtime tables.");
		}

		ReadMetadata();
		ulong[] instancePointers = image.ReadMappedUWordArray(image.ImageBase + 0x12D0650, 55709);
		_genericInstances = instancePointers.Select(static (p, i) => (p, i)).ToDictionary(static p => p.p, static p => p.i);
		_genericClasses = image.ReadMappedUWordArray(image.ImageBase + 0x10EAED0, 0x217B5);
		Binary = new Il2CppBinaryX64(image, status);
		ReadBinary(instancePointers);
	}

	private int Intern(ulong value)
	{
		if (_strings.TryGetValue(value, out int index))
		{
			return index;
		}

		string text = DecodeString(value);
		index = Metadata.Strings.Count;
		Metadata.Strings.Add(index, text);
		_strings.Add(value, index);
		return index;
	}

	private string DecodeString(ulong value)
	{
		// 0x180030F80 returns signed identifiers unchanged; 0x180007E00 formats them as uppercase hex.
		if ((long)value < 0)
		{
			return KnownNames.GetValueOrDefault(value, value.ToString("X16"));
		}

		if (value == uint.MaxValue)
		{
			return "";
		}

		int length = (int)(value >> 24 & 255);
		int offset = checked(0x169FE8 + (int)(value & 0xFFFFFF));
		int rounded = (length + 7) & ~7;
		if (offset > 0x6F3460 - length)
		{
			throw new InvalidDataException("HYG string identifier exceeds the encrypted string section.");
		}
		// The native decoder reads a full final word even when the string ends at the section boundary.
		CheckRange(_data, offset, rounded);

		Span<byte> bytes = stackalloc byte[rounded];
		uint state = (uint)(value ^ (value >> 32));
		for (int i = 0; i < rounded; i += 8)
		{
			ulong key = unchecked(
				0xAAC63EBF49472B80UL * (0x72CCD3F03E390400UL * state ^ 0x011D229A740608E4UL) + (i == 0 ? 0x542FD7FD5AA82566UL : 0x6DF5343A9F85232FUL)
			);
			BinaryPrimitives.WriteUInt64LittleEndian(bytes[i..], U64(_data, offset + i) ^ key);
			state = unchecked(state + 0x44DCFDC9);
		}
		return Encoding.UTF8.GetString(bytes[..length]);
	}

	private void ReadMetadata()
	{
		Metadata.Types = Records(_data, 0x3251D84, 61782, 92, ReadType);
		Metadata.Methods = Records(_data, 0x2175AA4, 534040, 32, ReadMethod);
		System.Collections.Immutable.ImmutableArray<Il2CppTypeDefinition> types = Metadata.Types;
		int fieldCount = types.Max(static t => t.FieldCount == 0 ? 0 : (int)t.FieldIndex + t.FieldCount);
		int propertyCount = types.Max(static t => t.PropertyCount == 0 ? 0 : (int)t.PropertyIndex + t.PropertyCount);
		int eventCount = types.Max(static t => t.EventCount == 0 ? 0 : (int)t.EventIndex + t.EventCount);
		int paramCount = Metadata.Methods.Max(static m => m.ParameterCount == 0 ? 0 : (int)m.ParameterStart + m.ParameterCount);
		if (
			fieldCount > (0xAE5A08 - 0x811DA8) / 12
			|| propertyCount > (0x3D6CCE8 - 0x3BDEE1C) / 20
			|| eventCount > (0x168880 - 0x164CE0) / 24
			|| paramCount > (0x207435C - 0x1AE1B44) / 12
		)
		{
			throw new InvalidDataException("HYG metadata member counts exceed their record sections.");
		}
		// SetupFields 0x180E2E8F0, GetParameterName 0x180E6B0B0.
		Metadata.Fields = Records(
			_data,
			0x811DA8,
			fieldCount,
			12,
			(d, i) =>
				new Il2CppFieldDefinition
				{
					TypeIndex = I32(d, 8) ^ 0x5F239F3B,
					NameIndex = Intern(U64(d, 0) ^ 0x7D3CA2570CE0B9B9),
					Token = 0x04000001u + (uint)i,
				}
		);
		Metadata.Params = Records(
			_data,
			0x1AE1B44,
			paramCount,
			12,
			(d, i) =>
				new Il2CppParameterDefinition
				{
					NameIndex = Intern(U64(d, 4) ^ 0x73CB6A497C142CB0),
					TypeIndex = I32(d, 0) ^ 0x13D7ADDE,
					Token = 0x08000001u + (uint)i,
				}
		);
		Metadata.Properties = Records(_data, 0x3BDEE1C, propertyCount, 20, ReadProperty);
		Metadata.Events = Records(_data, 0x164CE0, eventCount, 24, ReadEvent);
		Metadata.GenericContainers = Records(
			_data,
			0x3D9E3BC,
			8895,
			16,
			static (d, _) =>
				new Il2CppGenericContainer
				{
					IsMethod = (I32(d, 0) ^ 0x7F60F405) == 0 ? 0 : 1,
					GenericParameterStart = unchecked(I32(d, 4) - 0x4DA50CAB),
					TypeArgc = I32(d, 8) ^ 0x0E868971,
					OwnerIndex = I32(d, 12) ^ 0x2D234524,
				}
		);
		int genericParameters = Metadata.GenericContainers.Max(static c => (int)c.GenericParameterStart + c.TypeArgc);
		// GenericParameterInfo 0x180E28F80 and constraints 0x180025100.
		Metadata.GenericParameters = Records(
			_data,
			0x70EB8C,
			genericParameters,
			20,
			(d, _) =>
				new Il2CppGenericParameter
				{
					OwnerIndex = unchecked(I32(d, 8) - 0x5D3F2FE1),
					NameIndex = Intern(unchecked(U64(d, 0) - 0x4C9C21E6038AF92A)),
					ConstraintsStart = unchecked((short)(U16(d, 12) - 0x7BDC)),
					Flags = (ushort)(U16(d, 18) ^ 0x91C6),
					ConstraintsCount = unchecked((short)(U16(d, 16) - 0x6AC0)),
					Num = (ushort)(U16(d, 14) ^ 0x1AD0),
				}
		);
		int constraints = Metadata.GenericParameters.Max(static p => p.ConstraintsCount == 0 ? 0 : p.ConstraintsStart + p.ConstraintsCount);
		Metadata.GenericConstraintIndices = Records(_data, 0x107214, constraints, 4, static (d, _) => new TypeIndex(I32(d, 0)));
		Metadata.NestedTypeIndices = Records(
			_data,
			0x6F3460,
			types.Max(static t => t.NestedTypeCount == 0 ? 0 : (int)t.NestedTypeIndex + t.NestedTypeCount),
			4,
			static (d, _) => I32(d, 0)
		);
		Metadata.InterfaceUsageIndices = Records(
			_data,
			0x7444E4,
			types.Max(static t => t.InterfacesCount == 0 ? 0 : (int)t.InterfacesIndex + t.InterfacesCount),
			4,
			static (d, _) => new TypeIndex(I32(d, 0))
		);
		Metadata.InterfaceOffsets = Records(
			_data,
			0x10D4268,
			types.Max(static t => t.InterfaceOffsetsCount == 0 ? 0 : (int)t.InterfaceOffsetsStart + t.InterfaceOffsetsCount),
			8,
			static (d, _) => new Il2CppInterfaceOffsetPair { InterfaceTypeIndex = I32(d, 0), Offset = I32(d, 4) }
		);
		Metadata.VTableMethodIndices = Records(
			_data,
			0xAE98C0,
			types.Max(static t => t.VTableCount == 0 ? 0 : t.VTableIndex + t.VTableCount),
			4,
			static (d, _) => NormalizeUsage(U32(d, 0))
		);
		ReadAssemblies();
		ReadDefaultsAndAttributes();
		ReadLiterals();
	}
}
