using System.Collections.Immutable;
using System.Runtime.InteropServices;
using AssetRipper.Il2CppInspector.Next;
using AssetRipper.Il2CppInspector.Next.BinaryMetadata;
using AssetRipper.Il2CppInspector.Next.Metadata;
using AssetRipper.Il2CppInspector.Reflection;
using static AssetRipper.Il2CppInspector.MoraxReader;

namespace AssetRipper.Il2CppInspector.Plugin.HYG;

internal sealed partial class HygMetadata
{
	private readonly ulong[] _genericClasses;
	private readonly Dictionary<ulong, int> _genericInstances;

	private void ReadBinary(ulong[] instancePointers)
	{
		Binary.Metadata = Metadata;
		Image.Version = MetadataVersions.V290;
		// Initialize 0x180E0ED90: stock pointer arrays, with no registration objects remaining.
		ulong[] pointers = Image.ReadMappedUWordArray(Image.ImageBase + 0x2ED3800, 259373);
		Binary.TypeReferenceIndicesByAddress = pointers.Select(static (p, i) => (p, i)).ToDictionary(static p => p.p, static p => p.i);
		Binary.GenericInstances =
		[
			.. instancePointers.Select(p => new Il2CppGenericInst { TypeArgc = Image.ReadMappedUInt32(p), TypeArgv = Image.ReadMappedUInt64(p + 8) }),
		];
		Dictionary<ulong, int> classIndices = [];
		for (int i = 0; i < _genericClasses.Length; i++)
		{
			classIndices.TryAdd(_genericClasses[i], i);
		}

		Il2CppType[] types = new Il2CppType[pointers.Length];
		for (int i = 0; i < types.Length; i++)
		{
			byte[] d = Image.ReadMappedBytes(pointers[i], 16);
			uint value = U32(d, 8);
			if ((value & 0x5F000000) != 0 || (d[12] & ~1) != 0)
			{
				throw new InvalidDataException($"HYG type reference {i} contains unverified modifier flags.");
			}

			ulong data = U64(d, 0);
			if ((Il2CppTypeEnum)(byte)(value >> 16) == Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST)
			{
				if (!classIndices.TryGetValue(data, out int classIndex))
				{
					throw new InvalidDataException($"HYG type reference {i} points outside the generic class table.");
				}
				data = (ulong)classIndex;
			}
			types[i] = new()
			{
				Data = new() { Value = data },
				Value = value,
			};
		}
		Binary.TypeReferences = ImmutableCollectionsMarshal.AsImmutableArray(types);
		// GetGenericMethodFromIndex 0x1800200C0: class instance, method definition, method instance.
		byte[] specs = Image.ReadMappedBytes(Image.ImageBase + 0x133D340, 655417 * 12);
		Binary.MethodSpecs = Records(
			specs,
			0,
			655417,
			12,
			static (d, _) =>
				new Il2CppMethodSpec
				{
					ClassIndexIndex = unchecked(I32(d, 0) - 0x55310CEF),
					MethodDefinitionIndex = unchecked(I32(d, 4) - 0x29CE0D96),
					MethodIndexIndex = I32(d, 8) ^ 0x77B5C6DB,
				}
		);
		ValidateMetadata(Metadata, Binary, pointers);
		// Initialize 0x180E0ED90: the backwards loop starts at -2 * 0x16257;
		// its type-index load at base + 2 * i + 0x162DB4 starts at 0x10A458.
		for (int i = 0; i < 0x16257; i++)
		{
			int typeIndex = I32(_data, 0x10A458 + i * 4);
			int group = I32(_data, 8 + i * 4);
			if ((uint)typeIndex >= types.Length || (uint)group >= 22758)
			{
				throw new InvalidDataException($"HYG generic layout record {i} has an invalid type reference or layout group.");
			}

			Il2CppType type = types[typeIndex];
			if (type.Type != Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST || !GenericLayoutGroups.TryAdd(checked((int)type.Data.Value), group))
			{
				throw new InvalidDataException($"HYG generic layout record {i} must reference a distinct constructed generic type.");
			}
		}
		uint[] fieldOffsets = new uint[Metadata.Fields.Length];
		Il2CppTypeDefinitionSizes[] sizes = new Il2CppTypeDefinitionSizes[Metadata.Types.Length];
		for (int i = 0; i < sizes.Length; i++)
		{
			int group = DefinitionLayoutGroup(i);
			sizes[i] = LayoutSizes(group);
			Il2CppTypeDefinition type = Metadata.Types[i];
			for (int f = 0; f < type.FieldCount; f++)
			{
				fieldOffsets[type.FieldIndex + f] = LayoutFieldOffset(group, f);
			}
		}
		Binary.TypeDefinitionSizes = ImmutableCollectionsMarshal.AsImmutableArray(sizes);
		Binary.FieldOffsets = ImmutableCollectionsMarshal.AsImmutableArray(fieldOffsets);
		Binary.CodeRegistration = new();
		Binary.MetadataRegistration = new() { TypesCount = types.Length, MethodSpecsCount = Binary.MethodSpecs.Length };
		Binary.Modules = [];
		Binary.CustomAttributeGenerators = [];
		Binary.MethodInvokePointers = Image.ReadMappedUWordArray(Image.ImageBase + 0x277F470, 0x1B7F1);
		ulong[] methods = Image.ReadMappedUWordArray(Image.ImageBase + 0x285B400, Metadata.Methods.Length);
		ImmutableArray<int> invokers = Metadata.Methods.Select(static m => m.InvokerIndex).ToImmutableArray();
		// The fork uses one global method table. Share its normalized module across assembly names.
		Il2CppCodeGenModule module = new() { MethodPointerCount = (uint)methods.Length };
		Binary.ModuleMethodPointers.Add(module, methods);
		Binary.MethodInvokerIndices.Add(module, invokers);
		foreach (Il2CppImageDefinition image in Metadata.Images)
		{
			string name = Metadata.Strings[image.NameIndex];
			Binary.Modules.Add(name, module);
		}
		// InitializeGenericMethodTable 0x180E82980; inflated method pointers 0x180E56860.
		byte[] table = Image.ReadMappedBytes(Image.ImageBase + 0x1EFDC90, 0x8817E0);
		for (int i = 0; i < table.Length; i += 16)
		{
			int specIndex = I32(table, i);
			uint pointer = U32(table, i + 12) ^ 0x592952EE;
			int invoker = unchecked(I32(table, i + 4) - 0x3568DD5B);
			if ((uint)specIndex >= Binary.MethodSpecs.Length || pointer > 0x880D2 || invoker is < 0 or > 0x1B7F0)
			{
				throw new InvalidDataException($"HYG generic method table record {i / 16} has invalid method, pointer or invoker indices.");
			}

			Il2CppMethodSpec spec = Binary.MethodSpecs[specIndex];
			Binary.GenericMethodPointers.TryAdd(spec, Image.ReadMappedUInt64(Image.ImageBase + 0x1ABD5F0 + pointer * 8UL));
			Binary.GenericMethodInvokerIndices.TryAdd(spec, invoker);
		}
		ReadUsages();
	}

	internal override int DefinitionLayoutGroup(int definition) => I32(_data, 0x142B7FC + definition * 4);

	public override Il2CppTypeDefinitionSizes LayoutSizes(int group)
	{
		// Class setup 0x180022BF0: u16 thread/static/instance sizes, u8 alignment and flags, u32 field start.
		if ((uint)group >= 22758)
		{
			throw new InvalidDataException($"HYG layout group {group} exceeds the layout descriptor table.");
		}

		int o = 0xDF29A0 + group * 12;
		ushort nativeSize = Image.ReadMappedUInt16(Image.ImageBase + 0x2C6E4C0 + (ulong)group * 2);
		return new()
		{
			InstanceSize = U16(_data, o + 4),
			StaticFieldsSize = U16(_data, o + 2),
			ThreadStaticFieldsSize = U16(_data, o),
			NativeSize = nativeSize == ushort.MaxValue ? -1 : nativeSize,
		};
	}

	internal override int LayoutAlignment(int group)
	{
		if ((uint)group >= 22758)
		{
			throw new InvalidDataException($"HYG layout group {group} exceeds the layout descriptor table.");
		}
		byte alignment = _data[0xDF29A0 + group * 12 + 6];
		return alignment is 1 or 2 or 4 or 8 or 16
			? alignment
			: throw new InvalidDataException($"HYG layout group {group} has invalid alignment {alignment}.");
	}

	private uint RawFieldOffset(int group, int local)
	{
		if ((uint)group >= 22758 || local < 0)
		{
			throw new InvalidDataException($"HYG layout group {group} or local field {local} is out of range.");
		}
		long index = (long)I32(_data, 0xDF29A8 + group * 12) + local;
		if (index < 0 || index >= (0x3251D84 - 0x31C1DA4) / 4)
		{
			throw new InvalidDataException($"HYG layout group {group} field {local} exceeds the field offset table.");
		}

		return U32(_data, 0x31C1DA4 + (int)index * 4);
	}

	public override uint LayoutFieldOffset(int group, int local)
	{
		uint raw = RawFieldOffset(group, local);
		return (raw & 0x01000000) != 0 ? (raw & 0xFFFFFF) | 0x80000000 : raw & 0xFFFFFF;
	}

	public override int FieldStorageTag(Reflection.FieldInfo field)
	{
		TypeInfo type = field.DeclaringType;
		Il2CppTypeDefinition definition = type.Definition.IsValid ? type.Definition : type.GetGenericTypeDefinition().Definition;
		return (int)(RawFieldOffset(type.GameLayoutGroup ?? DefinitionLayoutGroup(type.Index), field.Index - (int)definition.FieldIndex) >> 24);
	}

	public override string StorageBase(uint tag) =>
		tag switch
		{
			0 => "klass->static_fields",
			1 => "thread static storage",
			2 => "global static storage",
			4 => "global static storage slot",
			_ => "unknown",
		};

	public override Reflection.TypeInfo? ResolveGenericType(TypeModel model, Il2CppType type)
	{
		if (type.Data.Value >= (ulong)_genericClasses.Length)
		{
			throw new InvalidDataException("HYG generic class index exceeds its table.");
		}
		ulong record = _genericClasses[(int)type.Data.Value];
		ulong definitionType = Image.ReadMappedUInt64(record);
		if (definitionType == 0)
		{
			return null;
		}

		ulong definition = Image.ReadMappedUInt64(definitionType);
		if (definition >= (ulong)Metadata.Types.Length || !_genericInstances.TryGetValue(Image.ReadMappedUInt64(record + 8), out int instance))
		{
			throw new InvalidDataException("HYG generic class has an invalid definition or argument list.");
		}
		TypeInfo[] arguments = model.ResolveGenericArguments(Binary.GenericInstances[instance]);
		TypeInfo result = model.TypesByDefinitionIndex[(int)definition].MakeGenericType(arguments);
		if (!result.IsEnum && GenericLayoutGroups.TryGetValue(checked((int)type.Data.Value), out int group))
		{
			result.SetGameLayoutGroup(group);
		}

		return result;
	}
}
