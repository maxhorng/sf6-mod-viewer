using BCnEncoder.Decoder;
using BCnEncoder.Shared;

namespace SF6Viewer.Formats.Tex;

/// <summary>
/// Decodes a texture to RGBA8 on the CPU, for thumbnails, export, and the Phase 1 texture viewer.
/// The 3D renderer (Phase 2+) should upload the BC data to the GPU as-is (S3TC/RGTC/BPTC), with no CPU decode.
/// </summary>
public static class TexDecoder
{
    public static byte[] DecodeRgba32(TexFile tex, int image = 0, int mip = 0)
    {
        var m = tex.Images[image][mip];
        var data = tex.GetMipData(image, mip);

        switch (tex.Format)
        {
            case DxgiFormat.R8G8B8A8_UNORM or DxgiFormat.R8G8B8A8_UNORM_SRGB:
                return data;
            case DxgiFormat.B8G8R8A8_UNORM or DxgiFormat.B8G8R8A8_UNORM_SRGB:
                for (int i = 0; i + 3 < data.Length; i += 4) (data[i], data[i + 2]) = (data[i + 2], data[i]);
                return data;
        }

        var bcFormat = tex.Format switch
        {
            DxgiFormat.BC1_UNORM or DxgiFormat.BC1_UNORM_SRGB => CompressionFormat.Bc1WithAlpha,
            DxgiFormat.BC2_UNORM or DxgiFormat.BC2_UNORM_SRGB => CompressionFormat.Bc2,
            DxgiFormat.BC3_UNORM or DxgiFormat.BC3_UNORM_SRGB => CompressionFormat.Bc3,
            DxgiFormat.BC4_UNORM or DxgiFormat.BC4_SNORM => CompressionFormat.Bc4,
            DxgiFormat.BC5_UNORM or DxgiFormat.BC5_SNORM => CompressionFormat.Bc5,
            DxgiFormat.BC7_UNORM or DxgiFormat.BC7_UNORM_SRGB => CompressionFormat.Bc7,
            _ => throw new NotSupportedException($"CPU decode for {tex.Format} is not implemented"),
        };

        // In strips of 64 rows on all cores (blocks are independent)
        var rgba = new byte[m.Width * m.Height * 4];
        int rowBytes = (m.Width + 3) / 4 * (bcFormat is CompressionFormat.Bc1WithAlpha or CompressionFormat.Bc4 ? 8 : 16), blockRows = (m.Height + 3) / 4;
        Parallel.For(0, (blockRows + 15) / 16, s =>
        {
            int first = s * 16, rows = Math.Min(16, blockRows - first), top = first * 4, height = Math.Min(rows * 4, m.Height - top);
            var decoder = new BcDecoder { Options = { IsParallel = false } };
            var pixels = decoder.DecodeRaw(data.AsSpan(first * rowBytes, rows * rowBytes).ToArray(), m.Width, height, bcFormat);
            for (int i = 0, o = top * m.Width * 4; i < pixels.Length; i++, o += 4)
            {
                var p = pixels[i];
                rgba[o] = p.r; rgba[o + 1] = p.g; rgba[o + 2] = p.b; rgba[o + 3] = p.a;
            }
        });

        // BC5 is usually a tangent-space normal map (RG only): rebuild Z so the preview looks right.
        if (tex.Format is DxgiFormat.BC5_UNORM)
            for (int i = 0; i < rgba.Length; i += 4)
            {
                float x = rgba[i] / 127.5f - 1f, y = rgba[i + 1] / 127.5f - 1f;
                float z = MathF.Sqrt(MathF.Max(0f, 1f - x * x - y * y));
                rgba[i + 2] = (byte)Math.Clamp((z + 1f) * 127.5f, 0, 255);
                rgba[i + 3] = 255;
            }
        return rgba;
    }
}
