namespace NvrGateway.Core;

/// <summary>抓图结果的 JPEG 校验与缓冲上限。</summary>
internal static class JpegImage
{
    public const int InitialBufferBytes = 2 * 1024 * 1024;
    public const int MaxBufferBytes = 8 * 1024 * 1024;

    public static bool IsJpeg(ReadOnlySpan<byte> data)
        => data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;

    public static AdapterSnapshotResult FromBytes(byte[]? data, string vendorCodePrefix)
    {
        if (data is null || data.Length == 0)
        {
            return AdapterSnapshotResult.Fail(
                "VENDOR_OPERATION_FAILED",
                "The device returned an empty snapshot.",
                vendorCodePrefix + "_EMPTY");
        }

        if (data.Length > MaxBufferBytes)
        {
            return AdapterSnapshotResult.Fail(
                "VENDOR_OPERATION_FAILED",
                "The snapshot exceeds the maximum allowed size.",
                vendorCodePrefix + "_TOO_LARGE");
        }

        if (!IsJpeg(data))
        {
            return AdapterSnapshotResult.Fail(
                "VENDOR_OPERATION_FAILED",
                "The device snapshot is not a JPEG image.",
                vendorCodePrefix + "_NOT_JPEG");
        }

        return AdapterSnapshotResult.Ok(data);
    }
}
