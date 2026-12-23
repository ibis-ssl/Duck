namespace Tracker.CaptureReplay;

internal enum Cm4FeedbackLayout { LegacySimulator, Common }

// シミュレーターの採点と通知の読み出しで同じワイヤ形式の判定を使う。送信元の判定は呼び出し側が行う。
internal static class Cm4FeedbackWire
{
    internal static Cm4FeedbackLayout? Identify(ReadOnlySpan<byte> data)
    {
        if (data.Length != 128 || data[0] != 0xab || data[1] is not (0xea or 0xeb)) return null;
        // 旧 simulator-cli は固定値 10、未使用の byte 60..127 はゼロ。CRC がたまたま 10 でも旧形式を優先する。
        if (data[1] == 0xea && data[2] == 10 && !data[60..].ContainsAnyExcept((byte)0))
            return Cm4FeedbackLayout.LegacySimulator;
        return data[2] == Crc8(data[3..]) ? Cm4FeedbackLayout.Common : null;
    }

    // 共通仕様の CRC-8/ATM。同期・機種・CRC 自身を除く byte 3..127 が対象。
    private static byte Crc8(ReadOnlySpan<byte> payload)
    {
        byte crc = 0;
        foreach (var value in payload)
        {
            crc ^= value;
            for (var i = 0; i < 8; i++)
                crc = unchecked((byte)((crc << 1) ^ ((crc & 0x80) == 0 ? 0 : 7)));
        }
        return crc;
    }
}
