using System.Buffers.Binary;

namespace IdeviceShared;

/// <summary>
/// Mach-O / Fat Mach-O 4-byte magic constants and detection helpers shared by IPA deep parsing
/// and extracted-IPA Unix permission inference.
/// </summary>
public static class MachOMagic
{
    public const uint FatBigEndian32 = 0xCAFEBABEu;
    public const uint FatBigEndian64 = 0xCAFEBABFu;
    public const uint FatLittleEndian32 = 0xBEBAFECAu;
    public const uint FatLittleEndian64 = 0xBFBAFECAu;
    public const uint ThinBigEndian32 = 0xFEEDFACEu;
    public const uint ThinBigEndian64 = 0xFEEDFACFu;
    public const uint ThinLittleEndian32 = 0xCEFAEDFEu;
    public const uint ThinLittleEndian64 = 0xCFFAEDFEu;

    public static bool TryReadMagic(ReadOnlySpan<byte> header, out uint magic)
    {
        if (header.Length < 4)
        {
            magic = 0;
            return false;
        }

        magic = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
        return true;
    }

    public static bool IsMachO(uint magic)
        => magic is FatBigEndian32 or FatBigEndian64
            or FatLittleEndian32 or FatLittleEndian64
            or ThinBigEndian32 or ThinBigEndian64
            or ThinLittleEndian32 or ThinLittleEndian64;

    public static bool IsMachO(ReadOnlySpan<byte> header)
        => TryReadMagic(header, out var magic) && IsMachO(magic);
}
