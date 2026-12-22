using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Sfm.ShaderVerifier.Warp;

internal sealed class SyntheticTextures : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly Dictionary<string, (ID3D11Resource Resource, ID3D11ShaderResourceView Srv)> _cache =
        new(StringComparer.Ordinal);

    public SyntheticTextures(ID3D11Device device)
    {
        _device = device;
    }

    public ID3D11ShaderResourceView GetOrCreate(string name, ShaderResourceViewDimension dimension)
    {
        var cacheKey = $"{(int)dimension}:{name}";
        if (_cache.TryGetValue(cacheKey, out var cached))
            return cached.Srv;

        var phase = ComputeNameHash(name) % 1000 * 0.013f;
        var entry = dimension switch
        {
            ShaderResourceViewDimension.Texture1D => CreateTexture1D(phase),
            ShaderResourceViewDimension.Texture3D => CreateTexture3D(phase),
            ShaderResourceViewDimension.TextureCube => CreateTexture2DArrayOrCube(phase, isCube: true, slices: 6),
            ShaderResourceViewDimension.TextureCubeArray => CreateTexture2DArrayOrCube(phase, isCube: true, slices: 12),
            ShaderResourceViewDimension.Texture2DArray => CreateTexture2DArrayOrCube(phase, isCube: false, slices: 4),
            _ => CreateTexture2D(name, phase),
        };

        _cache[cacheKey] = entry;
        return entry.Srv;
    }

    private (ID3D11Resource Resource, ID3D11ShaderResourceView Srv) CreateTexture1D(float phase)
    {
        const int sz = 64;
        var pixels = new float[sz * 4];
        for (var x = 0; x < sz; x++)
        {
            var u = (x + 0.5f) / sz;
            var idx = x * 4;
            pixels[idx + 0] = Math.Clamp(0.45f + (0.40f * MathF.Sin((u * 6.283f) + phase)), 0f, 1f);
            pixels[idx + 1] = Math.Clamp(0.50f + (0.35f * MathF.Cos((u * 6.283f) + phase)), 0f, 1f);
            pixels[idx + 2] = Math.Clamp(0.25f + (0.65f * u), 0f, 1f);
            pixels[idx + 3] = 1.0f;
        }

        var desc = new Texture1DDescription(Format.R32G32B32A32_Float, sz, arraySize: 1, mipLevels: 1);
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            var init = new SubresourceData(handle.AddrOfPinnedObject(), sz * 16);
            var tex = _device.CreateTexture1D(desc, [init]);
            var srv = _device.CreateShaderResourceView(tex);
            return (tex, srv);
        }
        finally
        {
            handle.Free();
        }
    }

    private (ID3D11Resource Resource, ID3D11ShaderResourceView Srv) CreateTexture3D(float phase)
    {
        const int s = 16;
        var vol = new float[s * s * s * 4];
        for (var z = 0; z < s; z++)
        for (var y = 0; y < s; y++)
        for (var x = 0; x < s; x++)
        {
            var u = (x + 0.5f) / s;
            var v = (y + 0.5f) / s;
            var w = (z + 0.5f) / s;
            var idx = ((((z * s) + y) * s) + x) * 4;
            vol[idx + 0] = Math.Clamp(0.35f + (0.45f * MathF.Sin((u * 6.283f) + phase)) + (0.15f * w), 0f, 1f);
            vol[idx + 1] = Math.Clamp(0.40f + (0.40f * MathF.Cos((v * 6.283f) + phase)) + (0.15f * u), 0f, 1f);
            vol[idx + 2] = Math.Clamp(0.30f + (0.50f * w) + (0.20f * v), 0f, 1f);
            vol[idx + 3] = Math.Clamp(0.25f + (0.65f * ((u + v + w) / 3.0f)), 0f, 1f);
        }

        var desc = new Texture3DDescription(
            Format.R32G32B32A32_Float,
            s, s, s,
            mipLevels: 1);

        var handle = GCHandle.Alloc(vol, GCHandleType.Pinned);
        try
        {
            var init = new SubresourceData(handle.AddrOfPinnedObject(), s * 16, s * s * 16);
            var tex = _device.CreateTexture3D(desc, [init]);
            var srvDesc = new ShaderResourceViewDescription(tex, Format.R32G32B32A32_Float, 0, 1);
            var srv = _device.CreateShaderResourceView(tex, srvDesc);
            return (tex, srv);
        }
        finally
        {
            handle.Free();
        }
    }

    private (ID3D11Resource Resource, ID3D11ShaderResourceView Srv) CreateTexture2DArrayOrCube(float phase, bool isCube, int slices)
    {
        const int sz = 32;
        var allPixels = new float[slices * sz * sz * 4];
        for (var sl = 0; sl < slices; sl++)
        {
            var sp = phase + (sl * 0.71f);
            for (var y = 0; y < sz; y++)
            for (var x = 0; x < sz; x++)
            {
                var u = (x + 0.5f) / sz;
                var v = (y + 0.5f) / sz;
                var idx = ((sl * sz * sz) + (y * sz) + x) * 4;
                allPixels[idx + 0] = Math.Clamp(0.40f + (0.40f * MathF.Sin((u * 6.283f) + sp)), 0f, 1f);
                allPixels[idx + 1] = Math.Clamp(0.45f + (0.40f * MathF.Cos((v * 6.283f) + (sp * 1.3f))), 0f, 1f);
                allPixels[idx + 2] = Math.Clamp(0.30f + (0.50f * u * v) + (0.15f * sl / slices), 0f, 1f);
                allPixels[idx + 3] = Math.Clamp(0.35f + (0.55f * ((0.5f * u) + (0.5f * v))), 0f, 1f);
            }
        }

        var desc = new Texture2DDescription(
            Format.R32G32B32A32_Float,
            sz, sz,
            arraySize: (uint)slices,
            mipLevels: 1,
            BindFlags.ShaderResource,
            ResourceUsage.Default,
            CpuAccessFlags.None,
            sampleCount: 1,
            sampleQuality: 0,
            isCube ? ResourceOptionFlags.TextureCube : ResourceOptionFlags.None);

        var handle = GCHandle.Alloc(allPixels, GCHandleType.Pinned);
        try
        {
            var basePtr = handle.AddrOfPinnedObject();
            var inits = new SubresourceData[slices];
            var sliceBytes = sz * sz * 16;
            for (var sl = 0; sl < slices; sl++)
                inits[sl] = new SubresourceData(IntPtr.Add(basePtr, sl * sliceBytes), sz * 16);

            var tex = _device.CreateTexture2D(desc, inits);
            var srvDesc = isCube
                ? slices > 6
                    ? new ShaderResourceViewDescription(tex, ShaderResourceViewDimension.TextureCubeArray, Format.R32G32B32A32_Float, 0, 1, 0, (uint)(slices / 6))
                    : new ShaderResourceViewDescription(tex, ShaderResourceViewDimension.TextureCube, Format.R32G32B32A32_Float, 0, 1)
                : new ShaderResourceViewDescription(tex, ShaderResourceViewDimension.Texture2DArray, Format.R32G32B32A32_Float, 0, 1, 0, (uint)slices);
            var srv = _device.CreateShaderResourceView(tex, srvDesc);
            return (tex, srv);
        }
        finally
        {
            handle.Free();
        }
    }

    private (ID3D11Resource Resource, ID3D11ShaderResourceView Srv) CreateTexture2D(string name, float phase)
    {
        const int sz = 64;
        var pixels = new float[sz * sz * 4];
        var isDepth = name.Contains("Depth", StringComparison.OrdinalIgnoreCase);
        for (var y = 0; y < sz; y++)
        for (var x = 0; x < sz; x++)
        {
            var u = (x + 0.5f) / sz;
            var v = (y + 0.5f) / sz;
            var idx = ((y * sz) + x) * 4;
            if (isDepth)
            {
                var d = 0.05f + (0.90f * ((0.5f * u) + (0.5f * v)));
                pixels[idx] = d;
                pixels[idx + 1] = d;
                pixels[idx + 2] = d;
                pixels[idx + 3] = 1.0f;
                continue;
            }

            var chk = (((x / 8) + (y / 8)) & 1) == 0 ? 0.15f : -0.15f;
            pixels[idx + 0] = Math.Clamp(0.45f + (0.35f * MathF.Sin((u * 6.283f) + phase)) + chk, 0f, 1f);
            pixels[idx + 1] = Math.Clamp(0.50f + (0.35f * MathF.Cos((v * 6.283f) + (phase * 1.7f))) - chk, 0f, 1f);
            pixels[idx + 2] = Math.Clamp(0.25f + (0.60f * u * v) + (0.15f * MathF.Sin(((u + v) * 9.0f) + phase)), 0f, 1f);
            pixels[idx + 3] = Math.Clamp(0.20f + (0.70f * ((0.5f * u) + (0.5f * v))), 0f, 1f);
        }

        var desc = new Texture2DDescription(
            Format.R32G32B32A32_Float,
            sz, sz,
            arraySize: 1,
            mipLevels: 1);

        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            var init = new SubresourceData(handle.AddrOfPinnedObject(), sz * 16);
            var tex = _device.CreateTexture2D(desc, [init]);
            var srv = _device.CreateShaderResourceView(tex);
            return (tex, srv);
        }
        finally
        {
            handle.Free();
        }
    }

    private static uint ComputeNameHash(string name)
    {
        var seed = 2166136261u;
        foreach (var c in name)
        {
            seed ^= c;
            seed *= 16777619u;
        }

        return seed;
    }

    public void Dispose()
    {
        foreach (var (resource, srv) in _cache.Values)
        {
            srv.Dispose();
            resource.Dispose();
        }

        _cache.Clear();
    }
}
