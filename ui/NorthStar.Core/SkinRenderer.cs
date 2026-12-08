using System.Numerics;

namespace NorthStar.Core;

public sealed record SkinTexture(byte[] Bgra, bool Slim = false);
public sealed record CapeTexture(byte[] Bgra);

public static class SkinRenderer
{
    public static SkinTexture Normalize(byte[] pixels, int width, int height, bool slim = false)
    {
        if (width != 64 || height is not (32 or 64) || pixels.Length != width * height * 4) throw new InvalidDataException("皮肤必须为 64×64 或 64×32 PNG。");
        if (height == 32 && slim) throw new InvalidDataException("传统皮肤不支持纤细手臂。");
        var normalized = new byte[64 * 64 * 4]; Array.Copy(pixels, normalized, pixels.Length);
        if (height == 32)
        {
            foreach (var (sx, dx) in new[] { (0, 16), (40, 32) })
                foreach (var (x, y, w, h, tx, ty) in new[] { (4, 16, 4, 4, 4, 48), (8, 16, 4, 4, 8, 48), (0, 20, 4, 12, 8, 52), (4, 20, 4, 12, 4, 52), (8, 20, 4, 12, 0, 52), (12, 20, 4, 12, 12, 52) })
                    for (var row = 0; row < h; row++) for (var col = 0; col < w; col++)
                        Array.Copy(pixels, ((y + row) * 64 + sx + x + w - 1 - col) * 4, normalized, ((ty + row) * 64 + dx + tx + col) * 4, 4);
            var opaqueHat = true;
            for (var y = 0; y < 16; y++) for (var x = 32; x < 64; x++) opaqueHat &= normalized[(y * 64 + x) * 4 + 3] == 255;
            if (opaqueHat) for (var y = 0; y < 16; y++) for (var x = 32; x < 64; x++) normalized[(y * 64 + x) * 4 + 3] = 0;
        }
        foreach (var (x, y, w, h) in new[] { (0, 0, 32, 16), (0, 16, 64, 16), (16, 48, 32, 16) })
            for (var row = y; row < y + h; row++) for (var col = x; col < x + w; col++) normalized[(row * 64 + col) * 4 + 3] = 255;
        return new(normalized, slim);
    }
    public static CapeTexture NormalizeCape(byte[] pixels, int width, int height)
    {
        if (width is < 64 or > 1024 || width % 64 != 0 || height * 2 != width || pixels.Length != width * height * 4) throw new InvalidDataException("披风预览尺寸无效。");
        var normalized = new byte[64 * 32 * 4]; var scale = width / 64;
        for (var y = 0; y < 32; y++) for (var x = 0; x < 64; x++)
            Array.Copy(pixels, ((y * scale) * width + x * scale) * 4, normalized, (y * 64 + x) * 4, 4);
        return new(normalized);
    }
    public static byte[] Render(SkinTexture skin, float yaw, float pitch, int width = 320, int height = 380, CapeTexture? cape = null)
    {
        if (width is < 16 or > 2048 || height is < 16 or > 2048) throw new ArgumentOutOfRangeException(nameof(width));
        if (skin.Bgra.Length != 64 * 64 * 4 || cape is not null && cape.Bgra.Length != 64 * 32 * 4) throw new InvalidDataException("纹理像素数量无效。");
        var texturePixels = skin.Bgra; var textureHeight = 64;
        var output = new byte[width * height * 4];
        var depth = Enumerable.Repeat(float.NegativeInfinity, width * height).ToArray();
        var rotation = Matrix4x4.CreateRotationY(yaw) * Matrix4x4.CreateRotationX(pitch);
        var scale = Math.Min(width / 24f, height / 37f);
        Vector3 Project(Vector3 point)
        {
            point.Y -= 16;
            point = Vector3.Transform(point, rotation);
            return new(point.X * scale + width / 2f, height / 2f - point.Y * scale, point.Z);
        }
        void Triangle(Vector3 p0, Vector3 p1, Vector3 p2, Vector2 uv0, Vector2 uv1, Vector2 uv2, float shade)
        {
            var a = Project(p0); var b = Project(p1); var c = Project(p2);
            var area = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
            if (Math.Abs(area) < 0.01f) return;
            var minX = Math.Clamp((int)Math.Floor(Math.Min(a.X, Math.Min(b.X, c.X))), 0, width - 1);
            var maxX = Math.Clamp((int)Math.Ceiling(Math.Max(a.X, Math.Max(b.X, c.X))), 0, width - 1);
            var minY = Math.Clamp((int)Math.Floor(Math.Min(a.Y, Math.Min(b.Y, c.Y))), 0, height - 1);
            var maxY = Math.Clamp((int)Math.Ceiling(Math.Max(a.Y, Math.Max(b.Y, c.Y))), 0, height - 1);
            for (var y = minY; y <= maxY; y++) for (var x = minX; x <= maxX; x++)
            {
                var u = ((b.Y - c.Y) * (x + .5f - c.X) + (c.X - b.X) * (y + .5f - c.Y)) / area;
                var v = ((c.Y - a.Y) * (x + .5f - c.X) + (a.X - c.X) * (y + .5f - c.Y)) / area;
                var w = 1 - u - v;
                if (u < 0 || v < 0 || w < 0) continue;
                var z = u * a.Z + v * b.Z + w * c.Z;
                var pixel = y * width + x;
                if (z <= depth[pixel]) continue;
                var uv = u * uv0 + v * uv1 + w * uv2;
                var tx = Math.Clamp((int)uv.X, 0, 63); var ty = Math.Clamp((int)uv.Y, 0, textureHeight - 1);
                var source = (ty * 64 + tx) * 4;
                if (texturePixels[source + 3] < 128) continue;
                depth[pixel] = z;
                for (var channel = 0; channel < 3; channel++) output[pixel * 4 + channel] = (byte)(texturePixels[source + channel] * shade);
                output[pixel * 4 + 3] = 255;
            }
        }
        void Face(Vector3 a, Vector3 b, Vector3 c, Vector3 d, int u, int v, int tw, int th, float shade)
        {
            Triangle(a, b, c, new(u, v), new(u + tw - .001f, v), new(u + tw - .001f, v + th - .001f), shade);
            Triangle(a, c, d, new(u, v), new(u + tw - .001f, v + th - .001f), new(u, v + th - .001f), shade);
        }
        void Cube(float x, float y, float z, int w, int h, int d, int u, int v, float inflate = 0)
        {
            var x0 = x - w / 2f - inflate; var x1 = x + w / 2f + inflate;
            var y0 = y - inflate; var y1 = y + h + inflate;
            var z0 = z - d / 2f - inflate; var z1 = z + d / 2f + inflate;
            Face(new(x0, y1, z1), new(x1, y1, z1), new(x1, y0, z1), new(x0, y0, z1), u + d, v + d, w, h, 1);
            Face(new(x1, y1, z0), new(x0, y1, z0), new(x0, y0, z0), new(x1, y0, z0), u + 2 * d + w, v + d, w, h, .7f);
            Face(new(x0, y1, z0), new(x0, y1, z1), new(x0, y0, z1), new(x0, y0, z0), u, v + d, d, h, .8f);
            Face(new(x1, y1, z1), new(x1, y1, z0), new(x1, y0, z0), new(x1, y0, z1), u + d + w, v + d, d, h, .85f);
            Face(new(x0, y1, z0), new(x1, y1, z0), new(x1, y1, z1), new(x0, y1, z1), u + d, v, w, d, 1);
            Face(new(x0, y0, z1), new(x1, y0, z1), new(x1, y0, z0), new(x0, y0, z0), u + d + w, v, w, d, .65f);
        }
        var armWidth = skin.Slim ? 3 : 4;
        Cube(0, 24, 0, 8, 8, 8, 0, 0); Cube(0, 12, 0, 8, 12, 4, 16, 16);
        Cube(-4 - armWidth / 2f, 12, 0, armWidth, 12, 4, 40, 16); Cube(4 + armWidth / 2f, 12, 0, armWidth, 12, 4, 32, 48);
        Cube(-2, 0, 0, 4, 12, 4, 0, 16); Cube(2, 0, 0, 4, 12, 4, 16, 48);
        Cube(0, 24, 0, 8, 8, 8, 32, 0, .5f); Cube(0, 12, 0, 8, 12, 4, 16, 32, .25f);
        Cube(-4 - armWidth / 2f, 12, 0, armWidth, 12, 4, 40, 32, .25f); Cube(4 + armWidth / 2f, 12, 0, armWidth, 12, 4, 48, 48, .25f);
        Cube(-2, 0, 0, 4, 12, 4, 0, 32, .25f); Cube(2, 0, 0, 4, 12, 4, 0, 48, .25f);
        if (cape is not null)
        {
            texturePixels = cape.Bgra; textureHeight = 32;
            Cube(0, 8, -2.8f, 10, 16, 1, 0, 0);
        }
        return output;
    }
}
