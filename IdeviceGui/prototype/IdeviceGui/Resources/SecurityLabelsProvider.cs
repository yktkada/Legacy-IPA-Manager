using IdeviceShared;

namespace IdeviceGui.Resources;

internal static class SecurityLabelsProvider
{
    public static AppSecurityLabels Current() => new(
        Encrypted: Strings.Main_DeviceApps_Crypt_Encrypted,
        PartiallyEncrypted: Strings.Main_DeviceApps_Crypt_PartiallyEncrypted,
        Decrypted: Strings.Main_DeviceApps_Crypt_Decrypted,
        Unencrypted: Strings.Main_DeviceApps_Crypt_Unencrypted,
        OriginOriginal: Strings.Main_DeviceApps_Origin_Original,
        OriginResigned: Strings.Main_DeviceApps_Origin_Resigned,
        OriginUnknown: Strings.Main_DeviceApps_Origin_Unknown,
        Multiple: Strings.Library_Common_Multiple,
        PurchaserMatchFormat: Strings.Main_Security_Purchaser_MatchFormat,
        PurchaserMismatchFormat: Strings.Main_Security_Purchaser_MismatchFormat,
        PurchaserUnknownFormat: Strings.Main_Security_Purchaser_UnknownFormat,
        PurchaserMissing: Strings.Main_Security_Purchaser_Missing,
        PurchaseDateFormat: Strings.Main_Security_PurchaseDateFormat,
        MetadataReliabilityNote: Strings.Main_Security_MetadataReliabilityNote,
        Decrypted32Only: Strings.Main_DeviceApps_Crypt_Decrypted32Only,
        Decrypted64Only: Strings.Main_DeviceApps_Crypt_Decrypted64Only);
}
