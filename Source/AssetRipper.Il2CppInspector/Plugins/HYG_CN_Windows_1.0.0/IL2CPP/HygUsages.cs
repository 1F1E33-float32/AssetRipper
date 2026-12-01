using AssetRipper.Il2CppInspector.Next.Metadata;
using AssetRipper.Il2CppInspector.Plugins;
using static AssetRipper.Il2CppInspector.MoraxReader;

namespace AssetRipper.Il2CppInspector.Plugin.HYG;

internal sealed partial class HygMetadata
{
	private readonly List<AdditionalMetadataUsage> _additionalUsages = [];
	public override IEnumerable<AdditionalMetadataUsage> AdditionalUsages => _additionalUsages;

	private void ReadUsages()
	{
		// InitializeRuntimeMetadata 0x180042820: four-bit kinds and a shared cache indexed by the low 24 bits.
		const int count = (0x15589A4 - 0x1486000) / 4;
		int fieldRefs = 0;
		for (int i = 0; i < count; i++)
		{
			uint value = U32(_data, 0x1486000 + i * 4);
			uint kind = value >> 28;
			int index = (int)(value & 0x0FFFFFFF);
			ulong address = Image.ImageBase + 0x50CCB80 + (ulong)i * 8;
			if (kind is >= 1 and <= 6)
			{
				Usages.Add(new((MetadataUsageType)kind, index, address));
				if (kind == 4)
				{
					fieldRefs = Math.Max(fieldRefs, index + 1);
				}
			}
			else if (kind is 7 or 8)
			{
				if (kind == 7)
				{
					fieldRefs = Math.Max(fieldRefs, index + 1);
				}

				_additionalUsages.Add(new("moraxRuntimeCaches", -1, address, $"RuntimeCache_{i}", "void *"));
			}
			else if (kind != 0)
			{
				throw new InvalidDataException($"HYG metadata usage {i} has unsupported kind {kind}.");
			}
		}
		Metadata.FieldRefs = Records(
			_data,
			0x168880,
			fieldRefs,
			8,
			static (d, _) => new Il2CppFieldRef { TypeIndex = unchecked(I32(d, 0) - 0x43A91B3B), FieldIndex = I32(d, 4) ^ 0x7397D653 }
		);
		// GetStringLiteralFromIndex 0x1800142F0 uses a separate linked BSS cache, outside the shared usage table.
		for (int i = 0; i < Metadata.StringLiterals.Length; i++)
		{
			Usages.Add(new(MetadataUsageType.StringLiteral, i, Image.ImageBase + 0x5271ED0 + (ulong)i * 8));
		}
	}
}
