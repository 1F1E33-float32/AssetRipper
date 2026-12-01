using System.Collections.Immutable;
using AssetRipper.Il2CppInspector.Next.BinaryMetadata;
using AssetRipper.Il2CppInspector.Next.Metadata;

namespace AssetRipper.Il2CppInspector;

internal abstract partial class MoraxAdapter
{
	private protected void ValidateMetadata(Metadata metadata, Il2CppBinary binary, ulong[] pointers)
	{
		ImmutableArray<Il2CppType> types = binary.TypeReferences;
		int nextType = 0;
		foreach (Il2CppImageDefinition image in metadata.Images)
		{
			if (image.TypeStart != nextType || (uint)image.AssemblyIndex >= metadata.Assemblies.Length)
			{
				throw new InvalidDataException("MORAX image definitions have invalid assembly indices or noncontiguous type ranges.");
			}

			nextType = checked(nextType + (int)image.TypeCount);
		}
		if (nextType != metadata.Types.Length)
		{
			throw new InvalidDataException("MORAX image type ranges do not cover the type definition table.");
		}

		foreach (Il2CppTypeDefinition type in metadata.Types)
		{
			Range("type fields", type.FieldIndex, type.FieldCount, metadata.Fields.Length);
			Range("type methods", type.MethodIndex, type.MethodCount, metadata.Methods.Length);
			Range("type properties", type.PropertyIndex, type.PropertyCount, metadata.Properties.Length);
			Range("type events", type.EventIndex, type.EventCount, metadata.Events.Length);
			Range("type interfaces", type.InterfacesIndex, type.InterfacesCount, metadata.InterfaceUsageIndices.Length);
			Range("type interface offsets", type.InterfaceOffsetsStart, type.InterfaceOffsetsCount, metadata.InterfaceOffsets.Length);
			Range("type nested types", type.NestedTypeIndex, type.NestedTypeCount, metadata.NestedTypeIndices.Length);
			Range("type vtable", type.VTableIndex, type.VTableCount, metadata.VTableMethodIndices.Length);
			Range("type by-value reference", type.ByValTypeIndex, 1, types.Length);
			Optional("type parent", type.ParentIndex, types.Length);
			Optional("type declaring type", type.DeclaringTypeIndex, types.Length);
			Optional("type element", type.ElementTypeIndex, types.Length);
			Optional("type generic container", type.GenericContainerIndex, metadata.GenericContainers.Length);
			for (int p = 0; p < type.PropertyCount; p++)
			{
				Il2CppPropertyDefinition property = metadata.Properties[type.PropertyIndex + p];
				Optional("property getter", property.Get, type.MethodCount);
				Optional("property setter", property.Set, type.MethodCount);
			}
			for (int e = 0; e < type.EventCount; e++)
			{
				Il2CppEventDefinition evt = metadata.Events[type.EventIndex + e];
				Range("event type", evt.TypeIndex, 1, types.Length);
				Optional("event add", evt.Add, type.MethodCount);
				Optional("event remove", evt.Remove, type.MethodCount);
				Optional("event raise", evt.Raise, type.MethodCount);
			}
			Il2CppType native = types[type.ByValTypeIndex];
			byte enumType = Image.ReadMappedBytes(pointers[type.ByValTypeIndex] + 12, 1)[0];
			if (type.Bitfield.ValueType != ((native.Value & 0x80000000) != 0) || type.Bitfield.EnumType != (enumType != 0))
			{
				throw new InvalidDataException("MORAX type definition flags disagree with their native type references.");
			}
		}
		foreach (Il2CppMethodDefinition method in metadata.Methods)
		{
			Range("method declaring type", method.DeclaringType, 1, metadata.Types.Length);
			Range("method return type", method.ReturnType, 1, types.Length);
			Range("method parameters", method.ParameterStart, method.ParameterCount, metadata.Params.Length);
			Optional("method generic container", method.GenericContainerIndex, metadata.GenericContainers.Length);
		}
		foreach (Il2CppFieldDefinition field in metadata.Fields)
		{
			Range("field type", field.TypeIndex, 1, types.Length);
		}

		foreach (Il2CppParameterDefinition parameter in metadata.Params)
		{
			Range("parameter type", parameter.TypeIndex, 1, types.Length);
		}

		foreach (Il2CppGenericContainer container in metadata.GenericContainers)
		{
			Range("generic container owner", container.OwnerIndex, 1, container.IsMethod != 0 ? metadata.Methods.Length : metadata.Types.Length);
			Range("generic parameters", container.GenericParameterStart, container.TypeArgc, metadata.GenericParameters.Length);
		}
		foreach (Il2CppGenericParameter parameter in metadata.GenericParameters)
		{
			Range("generic parameter owner", parameter.OwnerIndex, 1, metadata.GenericContainers.Length);
			Range("generic parameter constraints", parameter.ConstraintsStart, parameter.ConstraintsCount, metadata.GenericConstraintIndices.Length);
		}
		foreach (int index in metadata.NestedTypeIndices)
		{
			Range("nested type", index, 1, metadata.Types.Length);
		}

		foreach (TypeIndex index in metadata.InterfaceUsageIndices.Concat(metadata.GenericConstraintIndices))
		{
			Range("interface or constraint type", index, 1, types.Length);
		}

		foreach (Il2CppInterfaceOffsetPair pair in metadata.InterfaceOffsets)
		{
			Range("interface offset type", pair.InterfaceTypeIndex, 1, types.Length);
		}

		foreach (Il2CppMethodSpec spec in binary.MethodSpecs)
		{
			Range("method specification", spec.MethodDefinitionIndex, 1, metadata.Methods.Length);
			Optional("method class arguments", spec.ClassIndexIndex, binary.GenericInstances.Length);
			Optional("method generic arguments", spec.MethodIndexIndex, binary.GenericInstances.Length);
		}
	}

	private static void Optional(string name, int index, int total)
	{
		if (index != -1)
		{
			Range(name, index, 1, total);
		}
	}

	private static void Range(string name, int start, int count, int total)
	{
		if (count < 0 || (count != 0 && (start < 0 || start > total - count)))
		{
			throw new InvalidDataException($"MORAX {name} range ({start}, {count}) exceeds its table of {total} records.");
		}
	}
}
