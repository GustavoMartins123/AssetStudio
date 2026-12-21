using System;

namespace AssetStudio.Avalonia.Services.SpirV;

/// <summary>
/// Stage-isolated Direct3D register-to-Vulkan descriptor binding formula and inverse decode helpers.
/// Shared by DXBC translation, DXIL translation, and Vulkan pipeline layout reflection.
/// </summary>
internal static class SpirVDescriptorBindings
{
    internal const int SlotsPerBank = 256;
    internal const int BanksPerStage = 4;

    internal const int CbvBank = 0;
    internal const int SrvBank = 1;
    internal const int SamplerBank = 2;
    internal const int UavBank = 3;

    internal const int UavCounterSlotOffset = 128;

    /// <summary>
    /// Computes the packed stage-isolated Vulkan descriptor binding for a Direct3D register
    /// using <c>((stageIndex * 4 + bank) * 256 + slot)</c>.
    /// </summary>
    internal static int ComputeD3DRegisterBinding(int stageIndex, int bank, int slot)
    {
        if (stageIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stageIndex), stageIndex, "Shader stage index must be non-negative.");
        }
        if ((uint)bank >= BanksPerStage)
        {
            throw new ArgumentOutOfRangeException(nameof(bank), bank, $"Descriptor bank {bank} must be within [0, {BanksPerStage - 1}].");
        }
        if (slot < 0 || slot >= SlotsPerBank)
        {
            throw new NotSupportedException(
                $"Direct3D register slot {slot} in stage {stageIndex} (bank {bank}) exceeds supported binding bank range [0, {SlotsPerBank - 1}].");
        }
        return checked((stageIndex * BanksPerStage + bank) * SlotsPerBank + slot);
    }

    internal static int DecodeD3DSlot(int binding) => binding & (SlotsPerBank - 1);

    internal static int DecodeD3DBank(int binding) => (binding >> 8) & (BanksPerStage - 1);

    internal static int DecodeD3DStageIndex(int binding) => binding >> 10;

    internal static bool IsD3DUavBank(int binding) => DecodeD3DBank(binding) == UavBank;

    internal static bool IsD3DUavCounterSlot(int binding) =>
        IsD3DUavBank(binding) && DecodeD3DSlot(binding) >= UavCounterSlotOffset;
}
