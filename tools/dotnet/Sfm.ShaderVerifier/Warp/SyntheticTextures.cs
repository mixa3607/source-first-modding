using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Sfm.ShaderVerifier.Warp;

internal readonly record struct SyntheticTextureEntry(
    ID3D11Resource Resource,
    ID3D11ShaderResourceView Srv,
    int Width,
    int Height)
{
    public float[] ToTexelSize() =>
        [1.0f / Width, 1.0f / Height, Width, Height];
}

internal sealed class SyntheticTextures : IDisposable
{
    private const int Tex1DSize = 64;
    private const int Tex2DSize = 64;
    private const int Tex3DSize = 16;

    private const string MsaaInitVsHlsl = """
        struct VsOut { float4 pos : SV_Position; };
        VsOut main(uint id : SV_VertexID)
        {
            VsOut o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.pos = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.5, 1.0);
            return o;
        }
        """;

    private const string MsaaInitPsFloatHlsl = """
        cbuffer InitParams : register(b0) { float4 _Params; };
        float4 main(float4 pos : SV_Position, uint sampleIdx : SV_SampleIndex) : SV_Target
        {
            float2 uv = pos.xy / 64.0;
            float phase = _Params.x + _Params.y * 0.71 + (float)sampleIdx * _Params.z * 0.37;
            if (_Params.w > 0.5)
            {
                float d = saturate(0.08 + 0.80 * (0.5 * uv.x + 0.5 * uv.y) + 0.04 * (float)sampleIdx * _Params.z);
                return float4(d, d, d, 1.0);
            }
            return float4(
                saturate(0.35 + 0.45 * sin(uv.x * 6.283 + phase)),
                saturate(0.40 + 0.40 * cos(uv.y * 6.283 + phase * 1.3)),
                saturate(0.25 + 0.55 * uv.x * uv.y + 0.15 * (float)sampleIdx * _Params.z),
                saturate(0.30 + 0.60 * (0.5 * uv.x + 0.5 * uv.y)));
        }
        """;

    private const string MsaaInitPsUIntHlsl = """
        cbuffer InitParams : register(b0) { float4 _Params; };
        uint4 main(float4 pos : SV_Position, uint sampleIdx : SV_SampleIndex) : SV_Target
        {
            uint x = (uint)pos.x;
            uint y = (uint)pos.y;
            uint sl = (uint)_Params.y;
            uint seed = (uint)(_Params.x * 100.0);
            return uint4(
                1u + ((x + sl * 7u + sampleIdx * 3u + seed) & 255u),
                1u + ((y + sl * 11u + sampleIdx * 5u + seed) & 255u),
                1u + (((x ^ y) + sampleIdx * 13u + sl) & 255u),
                1u + ((sampleIdx + sl + 1u) & 255u));
        }
        """;

    private const string MsaaInitPsSIntHlsl = """
        cbuffer InitParams : register(b0) { float4 _Params; };
        int4 main(float4 pos : SV_Position, uint sampleIdx : SV_SampleIndex) : SV_Target
        {
            int x = (int)pos.x;
            int y = (int)pos.y;
            int sl = (int)_Params.y;
            int s = (int)sampleIdx;
            int seed = (int)(_Params.x * 100.0);
            return int4(
                ((x + sl * 7 + s * 3 + seed) % 120) - 60,
                ((y + sl * 11 + s * 5 + seed) % 120) - 60,
                (((x + y) + s * 13 + sl) % 120) + 1,
                s + sl + 1);
        }
        """;

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly Dictionary<string, SyntheticTextureEntry> _cache = new(StringComparer.Ordinal);

    private ID3D11VertexShader? _msaaVs;
    private ID3D11PixelShader? _msaaPsFloat;
    private ID3D11PixelShader? _msaaPsUInt;
    private ID3D11PixelShader? _msaaPsSInt;
    private ID3D11RasterizerState? _msaaRs;

    public SyntheticTextures(ID3D11Device device, ID3D11DeviceContext context)
    {
        _device = device;
        _context = context;
    }

    public SyntheticTextureEntry GetOrCreate(
        string name,
        ShaderResourceViewDimension dimension,
        ResourceReturnType returnType = ResourceReturnType.Float,
        uint numSamples = 0)
    {
        var format = ResolveTextureFormat(returnType);
        var effectiveSamples = dimension is ShaderResourceViewDimension.Texture2DMultisampled
            or ShaderResourceViewDimension.Texture2DMultisampledArray
            ? ResolveSampleCount(format, numSamples)
            : 1u;

        var cacheKey = $"{(int)dimension}:{(int)format}:{effectiveSamples}:{name}";
        if (_cache.TryGetValue(cacheKey, out var cached))
            return cached;

        var hash = ComputeNameHash(name);
        var phase = hash % 1000 * 0.013f;
        var entry = dimension switch
        {
            ShaderResourceViewDimension.Texture1D =>
                CreateTexture1DOrArray(hash, phase, format, returnType, isArray: false, slices: 1),
            ShaderResourceViewDimension.Texture1DArray =>
                CreateTexture1DOrArray(hash, phase, format, returnType, isArray: true, slices: 4),
            ShaderResourceViewDimension.Texture3D =>
                CreateTexture3D(hash, phase, format, returnType),
            ShaderResourceViewDimension.TextureCube =>
                CreateTexture2DArrayOrCube(hash, phase, format, returnType, isCube: true, slices: 6),
            ShaderResourceViewDimension.TextureCubeArray =>
                CreateTexture2DArrayOrCube(hash, phase, format, returnType, isCube: true, slices: 12),
            ShaderResourceViewDimension.Texture2DArray =>
                CreateTexture2DArrayOrCube(hash, phase, format, returnType, isCube: false, slices: 4),
            ShaderResourceViewDimension.Texture2DMultisampled =>
                CreateTexture2DMultisampled(name, phase, format, returnType, isArray: false, slices: 1, effectiveSamples),
            ShaderResourceViewDimension.Texture2DMultisampledArray =>
                CreateTexture2DMultisampled(name, phase, format, returnType, isArray: true, slices: 4, effectiveSamples),
            _ => CreateTexture2D(name, hash, phase, format, returnType),
        };

        _cache[cacheKey] = entry;
        return entry;
    }

    internal static Format ResolveTextureFormat(ResourceReturnType returnType) =>
        returnType switch
        {
            ResourceReturnType.UInt => Format.R32G32B32A32_UInt,
            ResourceReturnType.SInt => Format.R32G32B32A32_SInt,
            _ => Format.R32G32B32A32_Float,
        };

    private uint ResolveSampleCount(Format format, uint requestedSamples)
    {
        var candidate = requestedSamples is 0 or uint.MaxValue
            ? 4u
            : Math.Clamp(requestedSamples, 1u, 8u);

        uint[] fallbacks = candidate switch
        {
            >= 8u => [8u, 4u, 2u, 1u],
            >= 4u => [4u, 2u, 1u],
            >= 2u => [2u, 1u],
            _ => [1u],
        };

        foreach (var count in fallbacks)
        {
            if (_device.CheckMultisampleQualityLevels(format, count) > 0)
                return count;
        }

        return 1u;
    }

    private SyntheticTextureEntry CreateTexture1DOrArray(
        uint hash,
        float phase,
        Format format,
        ResourceReturnType returnType,
        bool isArray,
        int slices)
    {
        const int sz = Tex1DSize;
        var bytes = new byte[slices * sz * 16];
        for (var sl = 0; sl < slices; sl++)
        {
            var sp = phase + (sl * 0.71f);
            for (var x = 0; x < sz; x++)
            {
                var u = (x + 0.5f) / sz;
                var off = ((sl * sz) + x) * 16;
                WriteTexel(
                    bytes,
                    off,
                    returnType,
                    Math.Clamp(0.45f + (0.40f * MathF.Sin((u * 6.283f) + sp)), 0.05f, 0.95f),
                    Math.Clamp(0.50f + (0.35f * MathF.Cos((u * 6.283f) + sp)), 0.05f, 0.95f),
                    Math.Clamp(0.25f + (0.65f * u), 0.05f, 0.95f),
                    0.85f,
                    hash,
                    x,
                    0,
                    sl);
            }
        }

        var desc = new Texture1DDescription(format, sz, arraySize: (uint)slices, mipLevels: 1);
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var basePtr = handle.AddrOfPinnedObject();
            var inits = new SubresourceData[slices];
            var sliceBytes = sz * 16;
            for (var sl = 0; sl < slices; sl++)
                inits[sl] = new SubresourceData(IntPtr.Add(basePtr, sl * sliceBytes), (uint)sliceBytes);

            var tex = _device.CreateTexture1D(desc, inits);
            var srvDesc = isArray
                ? new ShaderResourceViewDescription(tex, isArray: true, format, 0, 1, 0, (uint)slices)
                : new ShaderResourceViewDescription(tex, isArray: false, format, 0, 1);
            var srv = _device.CreateShaderResourceView(tex, srvDesc);
            return new SyntheticTextureEntry(tex, srv, Width: sz, Height: 1);
        }
        finally
        {
            handle.Free();
        }
    }

    private SyntheticTextureEntry CreateTexture3D(
        uint hash,
        float phase,
        Format format,
        ResourceReturnType returnType)
    {
        const int s = Tex3DSize;
        var bytes = new byte[s * s * s * 16];
        for (var z = 0; z < s; z++)
        for (var y = 0; y < s; y++)
        for (var x = 0; x < s; x++)
        {
            var u = (x + 0.5f) / s;
            var v = (y + 0.5f) / s;
            var w = (z + 0.5f) / s;
            var off = ((((z * s) + y) * s) + x) * 16;
            WriteTexel(
                bytes,
                off,
                returnType,
                Math.Clamp(0.35f + (0.45f * MathF.Sin((u * 6.283f) + phase)) + (0.15f * w), 0.05f, 0.95f),
                Math.Clamp(0.40f + (0.40f * MathF.Cos((v * 6.283f) + phase)) + (0.15f * u), 0.05f, 0.95f),
                Math.Clamp(0.30f + (0.50f * w) + (0.20f * v), 0.05f, 0.95f),
                Math.Clamp(0.25f + (0.65f * ((u + v + w) / 3.0f)), 0.05f, 0.95f),
                hash,
                x,
                y,
                z);
        }

        var desc = new Texture3DDescription(format, s, s, s, mipLevels: 1);
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var init = new SubresourceData(handle.AddrOfPinnedObject(), s * 16, s * s * 16);
            var tex = _device.CreateTexture3D(desc, [init]);
            var srvDesc = new ShaderResourceViewDescription(tex, format, 0, 1);
            var srv = _device.CreateShaderResourceView(tex, srvDesc);
            return new SyntheticTextureEntry(tex, srv, Width: s, Height: s);
        }
        finally
        {
            handle.Free();
        }
    }

    private SyntheticTextureEntry CreateTexture2DArrayOrCube(
        uint hash,
        float phase,
        Format format,
        ResourceReturnType returnType,
        bool isCube,
        int slices)
    {
        const int sz = Tex2DSize;
        var bytes = new byte[slices * sz * sz * 16];
        for (var sl = 0; sl < slices; sl++)
        {
            var sp = phase + (sl * 0.71f);
            for (var y = 0; y < sz; y++)
            for (var x = 0; x < sz; x++)
            {
                var u = (x + 0.5f) / sz;
                var v = (y + 0.5f) / sz;
                var off = ((sl * sz * sz) + (y * sz) + x) * 16;
                WriteTexel(
                    bytes,
                    off,
                    returnType,
                    Math.Clamp(0.40f + (0.40f * MathF.Sin((u * 6.283f) + sp)), 0.05f, 0.95f),
                    Math.Clamp(0.45f + (0.40f * MathF.Cos((v * 6.283f) + (sp * 1.3f))), 0.05f, 0.95f),
                    Math.Clamp(0.30f + (0.50f * u * v) + (0.15f * sl / slices), 0.05f, 0.95f),
                    Math.Clamp(0.35f + (0.55f * ((0.5f * u) + (0.5f * v))), 0.05f, 0.95f),
                    hash,
                    x,
                    y,
                    sl);
            }
        }

        var desc = new Texture2DDescription(
            format,
            sz, sz,
            arraySize: (uint)slices,
            mipLevels: 1,
            BindFlags.ShaderResource,
            ResourceUsage.Default,
            CpuAccessFlags.None,
            sampleCount: 1,
            sampleQuality: 0,
            isCube ? ResourceOptionFlags.TextureCube : ResourceOptionFlags.None);

        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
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
                    ? new ShaderResourceViewDescription(tex, ShaderResourceViewDimension.TextureCubeArray, format, 0, 1, 0, (uint)(slices / 6))
                    : new ShaderResourceViewDescription(tex, ShaderResourceViewDimension.TextureCube, format, 0, 1)
                : new ShaderResourceViewDescription(tex, ShaderResourceViewDimension.Texture2DArray, format, 0, 1, 0, (uint)slices);
            var srv = _device.CreateShaderResourceView(tex, srvDesc);
            return new SyntheticTextureEntry(tex, srv, Width: sz, Height: sz);
        }
        finally
        {
            handle.Free();
        }
    }

    private SyntheticTextureEntry CreateTexture2D(
        string name,
        uint hash,
        float phase,
        Format format,
        ResourceReturnType returnType)
    {
        const int sz = Tex2DSize;
        var bytes = new byte[sz * sz * 16];
        var isDepth = name.Contains("Depth", StringComparison.OrdinalIgnoreCase) ||
                      name.Contains("Shadow", StringComparison.OrdinalIgnoreCase);

        for (var y = 0; y < sz; y++)
        for (var x = 0; x < sz; x++)
        {
            var u = (x + 0.5f) / sz;
            var v = (y + 0.5f) / sz;
            var off = ((y * sz) + x) * 16;
            if (isDepth && returnType is not (ResourceReturnType.UInt or ResourceReturnType.SInt))
            {
                var d = 0.05f + (0.90f * ((0.5f * u) + (0.5f * v)));
                WriteTexel(bytes, off, returnType, d, d, d, 1.0f, hash, x, y, 0);
                continue;
            }

            var chk = (((x / 8) + (y / 8)) & 1) == 0 ? 0.15f : -0.15f;
            WriteTexel(
                bytes,
                off,
                returnType,
                Math.Clamp(0.45f + (0.35f * MathF.Sin((u * 6.283f) + phase)) + chk, 0.05f, 0.95f),
                Math.Clamp(0.50f + (0.35f * MathF.Cos((v * 6.283f) + (phase * 1.7f))) - chk, 0.05f, 0.95f),
                Math.Clamp(0.25f + (0.60f * u * v) + (0.15f * MathF.Sin(((u + v) * 9.0f) + phase)), 0.05f, 0.95f),
                Math.Clamp(0.20f + (0.70f * ((0.5f * u) + (0.5f * v))), 0.05f, 0.95f),
                hash,
                x,
                y,
                0);
        }

        var desc = new Texture2DDescription(format, sz, sz, arraySize: 1, mipLevels: 1);
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var init = new SubresourceData(handle.AddrOfPinnedObject(), sz * 16);
            var tex = _device.CreateTexture2D(desc, [init]);
            var srv = _device.CreateShaderResourceView(tex);
            return new SyntheticTextureEntry(tex, srv, Width: sz, Height: sz);
        }
        finally
        {
            handle.Free();
        }
    }

    private SyntheticTextureEntry CreateTexture2DMultisampled(
        string name,
        float phase,
        Format format,
        ResourceReturnType returnType,
        bool isArray,
        int slices,
        uint sampleCount)
    {
        EnsureMsaaInitShaders();

        const int sz = Tex2DSize;
        var isDepth = name.Contains("Depth", StringComparison.OrdinalIgnoreCase) ||
                      name.Contains("Shadow", StringComparison.OrdinalIgnoreCase);

        var desc = new Texture2DDescription(
            format,
            sz, sz,
            arraySize: (uint)slices,
            mipLevels: 1,
            BindFlags.ShaderResource | BindFlags.RenderTarget,
            sampleCount: sampleCount);

        var tex = _device.CreateTexture2D(desc);
        var ps = returnType switch
        {
            ResourceReturnType.UInt => _msaaPsUInt!,
            ResourceReturnType.SInt => _msaaPsSInt!,
            _ => _msaaPsFloat!,
        };

        try
        {
            _context.ClearState();
            _context.IASetInputLayout(null);
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _context.RSSetState(_msaaRs);
            _context.RSSetViewport(new Viewport(0, 0, sz, sz, 0, 1));
            _context.VSSetShader(_msaaVs);
            _context.PSSetShader(ps);

            var invSamples = 1.0f / Math.Max(1u, sampleCount);
            for (var sl = 0; sl < slices; sl++)
            {
                var rtvDesc = isArray
                    ? new RenderTargetViewDescription(
                        tex,
                        RenderTargetViewDimension.Texture2DMultisampledArray,
                        format,
                        mipSlice: 0,
                        firstArraySlice: (uint)sl,
                        arraySize: 1)
                    : new RenderTargetViewDescription(
                        tex,
                        RenderTargetViewDimension.Texture2DMultisampled,
                        format);

                using var rtv = _device.CreateRenderTargetView(tex, rtvDesc);
                float[] cbData = [phase, sl, invSamples, isDepth ? 1.0f : 0.0f];
                using var cb = _device.CreateBuffer(cbData, BindFlags.ConstantBuffer);

                _context.OMSetRenderTargets(rtv);
                _context.PSSetConstantBuffer(0, cb);
                _context.Draw(3, 0);
            }
        }
        finally
        {
            _context.ClearState();
        }

        var srvDesc = isArray
            ? new ShaderResourceViewDescription(
                tex,
                ShaderResourceViewDimension.Texture2DMultisampledArray,
                format,
                mostDetailedMip: 0,
                mipLevels: 0,
                firstArraySlice: 0,
                arraySize: (uint)slices)
            : new ShaderResourceViewDescription(
                tex,
                ShaderResourceViewDimension.Texture2DMultisampled,
                format);

        var srv = _device.CreateShaderResourceView(tex, srvDesc);
        return new SyntheticTextureEntry(tex, srv, Width: sz, Height: sz);
    }

    private void EnsureMsaaInitShaders()
    {
        if (_msaaVs is not null)
            return;

        _msaaVs = _device.CreateVertexShader(CompileHlsl(MsaaInitVsHlsl, "main", "vs_5_0"));
        _msaaPsFloat = _device.CreatePixelShader(CompileHlsl(MsaaInitPsFloatHlsl, "main", "ps_5_0"));
        _msaaPsUInt = _device.CreatePixelShader(CompileHlsl(MsaaInitPsUIntHlsl, "main", "ps_5_0"));
        _msaaPsSInt = _device.CreatePixelShader(CompileHlsl(MsaaInitPsSIntHlsl, "main", "ps_5_0"));
        _msaaRs = _device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid)
        {
            DepthClipEnable = false,
            MultisampleEnable = true,
        });
    }

    private static byte[] CompileHlsl(string source, string entryPoint, string profile)
    {
        var bytecode = Compiler.Compile(source, entryPoint, "SyntheticMsaaInit.hlsl", profile);
        return bytecode.ToArray();
    }

    private static void WriteTexel(
        byte[] bytes,
        int off,
        ResourceReturnType returnType,
        float r,
        float g,
        float b,
        float a,
        uint hash,
        int x,
        int y,
        int z)
    {
        switch (returnType)
        {
            case ResourceReturnType.UInt:
            {
                var s = hash & 63u;
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(off + 0, 4), 1u + (((uint)x + ((uint)z * 7u) + s) & 255u));
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(off + 4, 4), 1u + (((uint)y + ((uint)z * 11u) + s) & 255u));
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(off + 8, 4), 1u + (((uint)(x ^ y) + (uint)z + s) & 255u));
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(off + 12, 4), 1u + (((uint)z + 1u) & 255u));
                break;
            }

            case ResourceReturnType.SInt:
            {
                var s = (int)(hash & 63u);
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(off + 0, 4), ((x + (z * 7) + s) % 120) - 60);
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(off + 4, 4), ((y + (z * 11) + s) % 120) - 60);
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(off + 8, 4), ((x + y + z + s) % 120) + 1);
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(off + 12, 4), z + 1);
                break;
            }

            default:
            {
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(off + 0, 4), r);
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(off + 4, 4), g);
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(off + 8, 4), b);
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(off + 12, 4), a);
                break;
            }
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
        foreach (var entry in _cache.Values)
        {
            entry.Srv.Dispose();
            entry.Resource.Dispose();
        }

        _cache.Clear();
        _msaaRs?.Dispose();
        _msaaPsSInt?.Dispose();
        _msaaPsUInt?.Dispose();
        _msaaPsFloat?.Dispose();
        _msaaVs?.Dispose();
    }
}
