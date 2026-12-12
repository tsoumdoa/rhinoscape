using Rhinoscape.App.Interop;

namespace Rhinoscape.App.Rendering;

/// <summary>Call with rendering stopped and the scene locked. Only the private
/// copies escape the lock, so encoding can overlap the next preview.</summary>
internal static class ExrCapture
{
    private static readonly float[] Linear = Enumerable.Range(0, 256).Select(i =>
    {
        float x = i / 255f;
        return x <= .04045f ? x / 12.92f : MathF.Pow((x + .055f) / 1.055f, 2.4f);
    }).ToArray();

    public static IReadOnlyList<ExrChannel> Read(CoreSession session, rs_frame_info expected, CancellationToken token)
    {
        var result = new List<ExrChannel>();
        void Check(bool read, rs_frame_info frame)
        {
            if (!read || frame.width != expected.width || frame.height != expected.height ||
                frame.scene_revision != expected.scene_revision || frame.samples != expected.samples ||
                frame.denoised != expected.denoised)
                throw new InvalidOperationException("Inconsistent render passes. Try exporting again.");
        }

        void Pass(RsPass pass, params string[] names)
        {
            token.ThrowIfCancellationRequested();
            float[]? data = null;
            Check(session.TryReadPass(pass, ref data, out int bytes, out uint channels, out var frame), frame);
            for (int i = 0; i < names.Length; ++i)
                result.Add(new(names[i], data!, (int)channels, i, bytes / sizeof(float)));
        }

        float[]? rgba = null;
        Check(session.TryReadLinear(ref rgba, out int stride, out var info), info);
        for (int i = 0; i < 4; ++i) result.Add(new("RGBA"[i].ToString(), rgba!, 4, i, stride / sizeof(float)));
        Pass(RsPass.Depth, "Z");
        Pass(RsPass.Ao, "AO");
        Pass(RsPass.ObjectId, "ObjectID");
        Pass(RsPass.Normal, "Normal.X", "Normal.Y", "Normal.Z");
        Pass(RsPass.Albedo, "Albedo.R", "Albedo.G", "Albedo.B");

        // The raw beauty has no look or mesh strokes. Preserve the displayed
        // result in a second layer, decoding sRGB before associating alpha.
        byte[]? pixels = null;
        Check(session.TryReadDisplay(ref pixels, out int row, out info), info);
        int w = (int)info.width, h = (int)info.height;
        var display = new float[checked(w * h * 4)];
        for (int y = 0; y < h; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < w; x++)
            {
                int src = y * row + x * 4, dst = (y * w + x) * 4;
                int alpha = pixels![src + 3];
                if (alpha == 0) continue;
                float a = alpha / 255f;
                display[dst + 3] = a;
                for (int k = 0; k < 3; k++)
                    display[dst + k] = a * Linear[Math.Min(255, (pixels[src + k] * 255 + alpha / 2) / alpha)];
            }
        }
        for (int i = 0; i < 4; ++i) result.Add(new("Display." + "RGBA"[i], display, 4, i, w * 4));
        return result;
    }
}
