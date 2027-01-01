namespace IdeviceShared;

/// <summary>
/// 购买账号状态（供资料库筛选、统计及无头 CLI 复用）。
/// </summary>
public enum PurchaserAccountState
{
    MyAccount = 0,
    OtherAccount = 1,
    NoRecord = 2,
}

/// <summary><see cref="PurchaserAccountState"/> 稳定协议键编解码。</summary>
public static class PurchaserAccountStateCodec
{
    public const string MyAccountKey = "myAccount";
    public const string OtherAccountKey = "otherAccount";
    public const string NoRecordKey = "noRecord";

    public static string ToKey(PurchaserAccountState state) => state switch
    {
        PurchaserAccountState.MyAccount => MyAccountKey,
        PurchaserAccountState.OtherAccount => OtherAccountKey,
        _ => NoRecordKey,
    };

    public static bool TryParseKey(string? raw, out PurchaserAccountState state)
    {
        var token = (raw ?? string.Empty).Trim();
        if (string.Equals(token, MyAccountKey, StringComparison.OrdinalIgnoreCase))
        {
            state = PurchaserAccountState.MyAccount;
            return true;
        }
        if (string.Equals(token, OtherAccountKey, StringComparison.OrdinalIgnoreCase))
        {
            state = PurchaserAccountState.OtherAccount;
            return true;
        }
        if (string.Equals(token, NoRecordKey, StringComparison.OrdinalIgnoreCase))
        {
            state = PurchaserAccountState.NoRecord;
            return true;
        }

        state = default;
        return false;
    }
}
