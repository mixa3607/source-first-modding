using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Sfm.Common.Models;
using Sfm.ShaderVerifier.Models;
using Sfm.ShaderVerifier.Validation;
using Sfm.UnityShaderCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Sfm.ShaderVerifier.Warp;

/// <summary>
/// Headless Direct3D 11 WARP black-box pixel, MRT (RT0..RT3), and depth (D32_FLOAT)
/// equivalence evaluator comparing Original DXBC against Recompiled DXBC.
/// </summary>
internal sealed class WarpEvaluator : IDisposable
{
    private const int RtWidth = 64;
    private const int RtHeight = 64;
    private const int MaxMrt = 4;
    private const float Sentinel = -999.0f;

    [StructLayout(LayoutKind.Sequential)]
    private struct TestVertex
    {
        public float PosX, PosY, PosZ, PosW;
        public float NorX, NorY, NorZ, NorW;
        public float TanX, TanY, TanZ, TanW;
        public float ColR, ColG, ColB, ColA;
        public float Uv0X, Uv0Y, Uv0Z, Uv0W;
        public float Uv1X, Uv1Y, Uv1Z, Uv1W;
        public float Uv2X, Uv2Y, Uv2Z, Uv2W;
        public float Uv3X, Uv3Y, Uv3Z, Uv3W;
    }

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11Texture2D[] _rtTex = new ID3D11Texture2D[MaxMrt];
    private readonly ID3D11RenderTargetView[] _rtv = new ID3D11RenderTargetView[MaxMrt];
    private readonly ID3D11Texture2D[] _stagingRt = new ID3D11Texture2D[MaxMrt];
    private readonly ID3D11Texture2D _depthTex;
    private readonly ID3D11DepthStencilView _dsv;
    private readonly ID3D11Texture2D _stagingDepth;
    private readonly ID3D11DepthStencilState _dsState;
    private readonly ID3D11Buffer _vb;
    private readonly uint _vertexCount;
    private readonly ID3D11RasterizerState _rsState;
    private readonly ID3D11SamplerState _sampler;
    private readonly ID3D11SamplerState _comparisonSampler;
    private readonly SyntheticTextures _textures;

    public WarpEvaluator()
    {
        FeatureLevel[] featureLevels = [FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0];
        D3D11.D3D11CreateDevice(
            null,
            DriverType.Warp,
            DeviceCreationFlags.None,
            featureLevels,
            out _device,
            out _context).CheckError();

        var rtDesc = new Texture2DDescription(
            Format.R32G32B32A32_Float,
            RtWidth, RtHeight,
            arraySize: 1,
            mipLevels: 1,
            BindFlags.RenderTarget);
        var stagingDesc = rtDesc with
        {
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
        };

        for (var i = 0; i < MaxMrt; i++)
        {
            _rtTex[i] = _device.CreateTexture2D(rtDesc);
            _rtv[i] = _device.CreateRenderTargetView(_rtTex[i]);
            _stagingRt[i] = _device.CreateTexture2D(stagingDesc);
        }

        var depthDesc = new Texture2DDescription(
            Format.R32_Typeless,
            RtWidth, RtHeight,
            arraySize: 1,
            mipLevels: 1,
            BindFlags.DepthStencil);
        _depthTex = _device.CreateTexture2D(depthDesc);
        _dsv = _device.CreateDepthStencilView(
            _depthTex,
            new DepthStencilViewDescription(_depthTex, DepthStencilViewDimension.Texture2D, Format.D32_Float));
        _stagingDepth = _device.CreateTexture2D(depthDesc with
        {
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
        });

        _dsState = _device.CreateDepthStencilState(new DepthStencilDescription(
            depthEnable: true,
            DepthWriteMask.All,
            ComparisonFunction.Always));

        _rsState = _device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid)
        {
            DepthClipEnable = false,
        });

        _sampler = _device.CreateSamplerState(new SamplerDescription(
            Filter.MinMagMipLinear,
            TextureAddressMode.Clamp,
            TextureAddressMode.Clamp,
            TextureAddressMode.Clamp,
            mipLODBias: 0f,
            maxAnisotropy: 1,
            minLOD: 0f,
            maxLOD: float.MaxValue));

        _comparisonSampler = _device.CreateSamplerState(new SamplerDescription(
            Filter.ComparisonMinMagLinearMipPoint,
            TextureAddressMode.Clamp,
            TextureAddressMode.Clamp,
            TextureAddressMode.Clamp,
            mipLODBias: 0f,
            maxAnisotropy: 1,
            ComparisonFunction.LessEqual,
            default,
            minLOD: 0f,
            maxLOD: float.MaxValue));

        var verts = BuildVertexGrid(4);
        _vertexCount = (uint)verts.Length;
        _vb = _device.CreateBuffer(verts, BindFlags.VertexBuffer);
        _textures = new SyntheticTextures(_device);
    }

    public WarpEvalResult Evaluate(
        byte[] origVs,
        CompiledStageBindings origVsB,
        DxbcStageInfo origVsInfo,
        byte[] origPs,
        CompiledStageBindings origPsB,
        DxbcStageInfo origPsInfo,
        byte[] newVs,
        CompiledStageBindings newVsB,
        DxbcStageInfo newVsInfo,
        byte[] newPs,
        CompiledStageBindings newPsB,
        DxbcStageInfo newPsInfo,
        IReadOnlyDictionary<string, ShaderContractProperty> propHints,
        int frames = 4)
    {
        try
        {
            var targets = Math.Max(
                DxbcReflectionInspector.CountPixelTargets(origPsInfo.Outputs),
                DxbcReflectionInspector.CountPixelTargets(newPsInfo.Outputs));
            var accumulator = new FrameComparisonAccumulator(RtWidth, RtHeight, Sentinel, targets);

            using var origVsShader = _device.CreateVertexShader(origVs);
            using var origPsShader = _device.CreatePixelShader(origPs);
            using var origLayout = CreateInputLayoutForVs(origVs, origVsInfo.Inputs);
            using var newVsShader = _device.CreateVertexShader(newVs);
            using var newPsShader = _device.CreatePixelShader(newPs);
            using var newLayout = CreateInputLayoutForVs(newVs, newVsInfo.Inputs);

            void RunProbeFrame(FrameComparisonAccumulator targetAcc, int frameIdx, bool zeroFallback)
            {
                var env = ProbeUniforms.BuildLogicalUniforms(frameIdx, propHints, zeroFallback);
                var (origRts, origDepth) = RenderOne(
                    origVsShader, origLayout, origVsB, origVsInfo.Reflection,
                    origPsShader, origPsB, origPsInfo.Reflection,
                    env, propHints, targets, zeroFallback);
                var (newRts, newDepth) = RenderOne(
                    newVsShader, newLayout, newVsB, newVsInfo.Reflection,
                    newPsShader, newPsB, newPsInfo.Reflection,
                    env, propHints, targets, zeroFallback);
                targetAcc.Accumulate(origRts, origDepth, newRts, newDepth);
            }

            for (var frame = 0; frame < frames; frame++)
                RunProbeFrame(accumulator, frame, zeroFallback: false);

            if (accumulator.Result.ActivePixelsOrig == 0 && accumulator.Result.ActivePixelsNew == 0)
            {
                accumulator = new FrameComparisonAccumulator(RtWidth, RtHeight, Sentinel, targets);
                RunProbeFrame(accumulator, 0, zeroFallback: true);
            }

            return accumulator.Finalize(ProbeUniforms.UsesTransformMatrix(origVsB));
        }
        catch (Exception ex)
        {
            return new WarpEvalResult { Ok = false, Error = ex.Message };
        }
    }

    private (float[][] Rts, float[] Depth) RenderOne(
        ID3D11VertexShader vs,
        ID3D11InputLayout? layout,
        CompiledStageBindings vsB,
        StageReflectionInfo vsRefl,
        ID3D11PixelShader ps,
        CompiledStageBindings psB,
        StageReflectionInfo psRefl,
        Dictionary<string, float[]> env,
        IReadOnlyDictionary<string, ShaderContractProperty> propHints,
        int targets,
        bool zeroFallback)
    {
        var tempBufs = new List<ID3D11Buffer>();

        try
        {
            var clearColor = new Color4(Sentinel, Sentinel, Sentinel, Sentinel);
            var activeRtvs = new ID3D11RenderTargetView[targets];
            for (var i = 0; i < targets; i++)
            {
                _context.ClearRenderTargetView(_rtv[i], clearColor);
                activeRtvs[i] = _rtv[i];
            }

            _context.OMSetRenderTargets(activeRtvs, _dsv);

            _context.ClearDepthStencilView(_dsv, DepthStencilClearFlags.Depth, 1.0f, 0);
            _context.OMSetDepthStencilState(_dsState);
            _context.RSSetState(_rsState);
            _context.RSSetViewport(new Viewport(0, 0, RtWidth, RtHeight, 0, 1));

            _context.IASetInputLayout(layout);
            _context.IASetVertexBuffer(0, _vb, (uint)Unsafe.SizeOf<TestVertex>());
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

            _context.VSSetShader(vs);
            _context.PSSetShader(ps);

            BindConstantBuffers(vsB, vsRefl, isVs: true, env, propHints, tempBufs, zeroFallback);
            BindConstantBuffers(psB, psRefl, isVs: false, env, propHints, tempBufs, zeroFallback);
            BindTextures(vsB, vsRefl, isVs: true);
            BindTextures(psB, psRefl, isVs: false);

            _context.Draw(_vertexCount, 0);

            var rts = new float[targets][];
            for (var i = 0; i < targets; i++)
                rts[i] = ReadBackFloatTexture(_rtTex[i], _stagingRt[i], floatsPerPixel: 4);

            var depth = ReadBackFloatTexture(_depthTex, _stagingDepth, floatsPerPixel: 1);
            return (rts, depth);
        }
        finally
        {
            _context.ClearState();
            foreach (var buf in tempBufs)
                buf.Dispose();
        }
    }

    private float[] ReadBackFloatTexture(ID3D11Texture2D source, ID3D11Texture2D staging, int floatsPerPixel)
    {
        _context.CopyResource(staging, source);
        var mapped = _context.Map(staging, 0);
        try
        {
            var rowFloats = RtWidth * floatsPerPixel;
            var result = new float[RtHeight * rowFloats];
            for (var y = 0; y < RtHeight; y++)
                Marshal.Copy(IntPtr.Add(mapped.DataPointer, (int)(y * mapped.RowPitch)), result, y * rowFloats, rowFloats);
            return result;
        }
        finally
        {
            _context.Unmap(staging, 0);
        }
    }

    private ID3D11InputLayout? CreateInputLayoutForVs(byte[] vsDxbc, IReadOnlyList<SignatureElement> inputs)
    {
        var elements = new List<InputElementDescription>();
        foreach (var inp in inputs)
        {
            var upper = inp.SemanticName.ToUpperInvariant();
            if (upper.StartsWith("SV_", StringComparison.Ordinal))
                continue;

            uint byteOff = upper switch
            {
                "POSITION" => 0,
                "NORMAL" => 16,
                "TANGENT" => 32,
                "COLOR" => 48,
                "TEXCOORD" when inp.SemanticIndex == 0 => 64,
                "TEXCOORD" when inp.SemanticIndex == 1 => 80,
                "TEXCOORD" when inp.SemanticIndex == 2 => 96,
                "TEXCOORD" => 112,
                _ => 64,
            };
            var fmt = inp.ComponentType switch
            {
                1 => Format.R32G32B32A32_UInt,
                2 => Format.R32G32B32A32_SInt,
                _ => Format.R32G32B32A32_Float,
            };
            elements.Add(new InputElementDescription(inp.SemanticName, inp.SemanticIndex, fmt, byteOff, 0));
        }

        return elements.Count == 0 ? null : _device.CreateInputLayout(elements.ToArray(), vsDxbc);
    }

    private void BindConstantBuffers(
        CompiledStageBindings bindings,
        StageReflectionInfo stageRefl,
        bool isVs,
        Dictionary<string, float[]> env,
        IReadOnlyDictionary<string, ShaderContractProperty> propHints,
        List<ID3D11Buffer> tempBufs,
        bool zeroFallback)
    {
        foreach (var cb in bindings.ConstantBuffers.Values)
        {
            if (cb.Slot is < 0 or > 13)
                continue;

            var size = Math.Max(16, (Math.Max(cb.Size, 16) + 15) / 16 * 16);
            foreach (var v in cb.Vars)
            {
                var end = v.Offset + ComputeVarByteSpan(v);
                if (end > size)
                    size = (end + 15) / 16 * 16;
            }

            var raw = new byte[size];
            foreach (var v in cb.Vars)
            {
                var rows = Math.Max(1, v.Rows);
                var cols = Math.Max(1, v.Cols);
                var arrayCount = Math.Max(1, v.ArraySize);
                var elemScalars = rows * cols;
                var totalScalars = elemScalars * arrayCount;
                var vals = ProbeUniforms.GetUniformValues(
                    v.Name,
                    v.IsMatrix ? Math.Max(16, totalScalars) : Math.Max(4, totalScalars),
                    env,
                    zeroFallback);

                var varType = ResolveVarType(v.Name, stageRefl, propHints);
                WriteVarToBuffer(raw, v, rows, cols, arrayCount, vals, varType);
            }

            var buf = _device.CreateBuffer(raw, BindFlags.ConstantBuffer);
            tempBufs.Add(buf);
            if (isVs)
                _context.VSSetConstantBuffer((uint)cb.Slot, buf);
            else
                _context.PSSetConstantBuffer((uint)cb.Slot, buf);
        }
    }

    private static int ComputeVarByteSpan(ShaderVarBinding v)
    {
        var rows = Math.Max(1, v.Rows);
        var cols = Math.Max(1, v.Cols);
        var arrayCount = Math.Max(1, v.ArraySize);
        if (v.IsMatrix)
            return arrayCount * rows * 16;

        return v.ArraySize > 0
            ? ((arrayCount - 1) * 16) + (rows * cols * 4)
            : rows * cols * 4;
    }

    private static ShaderVariableType ResolveVarType(
        string name,
        StageReflectionInfo stageRefl,
        IReadOnlyDictionary<string, ShaderContractProperty> propHints)
    {
        if (stageRefl.VariableTypes.TryGetValue(name, out var reflected))
            return reflected;

        return propHints.TryGetValue(name, out var prop) && prop.Type == 5
            ? ShaderVariableType.Int
            : ShaderVariableType.Float;
    }

    private static void WriteVarToBuffer(
        byte[] raw,
        ShaderVarBinding v,
        int rows,
        int cols,
        int arrayCount,
        float[] vals,
        ShaderVariableType varType)
    {
        var valIdx = 0;
        if (v.IsMatrix)
        {
            var matStride = rows * 16;
            for (var a = 0; a < arrayCount; a++)
            {
                var matBase = v.Offset + (a * matStride);
                for (var r = 0; r < rows; r++)
                {
                    var rowBase = matBase + (r * 16);
                    for (var c = 0; c < cols; c++)
                    {
                        WriteScalar(raw, rowBase + (c * 4), vals[valIdx % vals.Length], varType);
                        valIdx++;
                    }
                }
            }

            return;
        }

        var elemScalars = rows * cols;
        for (var a = 0; a < arrayCount; a++)
        {
            var elemBase = v.ArraySize > 0 ? v.Offset + (a * 16) : v.Offset;
            for (var i = 0; i < elemScalars; i++)
            {
                WriteScalar(raw, elemBase + (i * 4), vals[valIdx % vals.Length], varType);
                valIdx++;
            }
        }
    }

    private static void WriteScalar(byte[] raw, int off, float value, ShaderVariableType varType)
    {
        if (off < 0 || off + 4 > raw.Length)
            return;

        switch (varType)
        {
            case ShaderVariableType.Int:
                BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(off, 4), ToSmallInt(value));
                break;
            case ShaderVariableType.UInt:
                BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(off, 4), (uint)Math.Max(0, ToSmallInt(value)));
                break;
            case ShaderVariableType.Bool:
                BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(off, 4), value > 0.5f ? 1 : 0);
                break;
            default:
                BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(off, 4), value);
                break;
        }
    }

    private static int ToSmallInt(float value) =>
        value is >= 0f and <= 1f && Math.Abs(value - MathF.Round(value)) > 1e-3f
            ? (int)Math.Clamp(MathF.Round(value * 3f), 0f, 3f)
            : (int)Math.Clamp(MathF.Round(value), -4f, 4f);

    private void BindTextures(
        CompiledStageBindings bindings,
        StageReflectionInfo stageRefl,
        bool isVs)
    {
        var boundSamplers = new HashSet<int>();
        foreach (var (sSlot, isComparison) in stageRefl.SamplerIsComparison)
        {
            if (sSlot is < 0 or > 15)
                continue;

            var sampler = isComparison ? _comparisonSampler : _sampler;
            if (isVs)
                _context.VSSetSampler((uint)sSlot, sampler);
            else
                _context.PSSetSampler((uint)sSlot, sampler);
            boundSamplers.Add(sSlot);
        }

        foreach (var tex in bindings.Textures)
        {
            if (tex.TSlot is < 0 or > 15)
                continue;

            var dim = stageRefl.ResourceDimensions.TryGetValue(tex.TSlot, out var d)
                ? d
                : ShaderResourceViewDimension.Texture2D;
            var srv = _textures.GetOrCreate(tex.Name, dim);
            var sSlot = tex.SSlot is >= 0 and <= 15 ? tex.SSlot : tex.TSlot;

            if (isVs)
            {
                _context.VSSetShaderResource((uint)tex.TSlot, srv);
                if (boundSamplers.Add(sSlot))
                    _context.VSSetSampler((uint)sSlot, _sampler);
            }
            else
            {
                _context.PSSetShaderResource((uint)tex.TSlot, srv);
                if (boundSamplers.Add(sSlot))
                    _context.PSSetSampler((uint)sSlot, _sampler);
            }
        }
    }

    private static TestVertex[] BuildVertexGrid(int n)
    {
        var list = new List<TestVertex>(n * n * 6);
        for (var iy = 0; iy < n; iy++)
        {
            for (var ix = 0; ix < n; ix++)
            {
                var v00 = MakeVertex(ix, iy, n);
                var v10 = MakeVertex(ix + 1, iy, n);
                var v01 = MakeVertex(ix, iy + 1, n);
                var v11 = MakeVertex(ix + 1, iy + 1, n);
                list.Add(v00);
                list.Add(v10);
                list.Add(v11);
                list.Add(v00);
                list.Add(v11);
                list.Add(v01);
            }
        }

        return [.. list];
    }

    private static TestVertex MakeVertex(int ix, int iy, int n)
    {
        var u = (float)ix / n;
        var v = (float)iy / n;
        var nx = (u - 0.5f) * 0.7f;
        var ny = (v - 0.5f) * 0.7f;
        const float nz = 0.85f;
        var nlen = MathF.Sqrt((nx * nx) + (ny * ny) + (nz * nz));
        return new TestVertex
        {
            PosX = -1.5f + (3.0f * u), PosY = -1.5f + (3.0f * v), PosZ = 0.25f + (0.35f * u) + (0.2f * v), PosW = 1.0f,
            NorX = nx / nlen, NorY = ny / nlen, NorZ = nz / nlen, NorW = 0.0f,
            TanX = 0.9f, TanY = 0.3f * u, TanZ = -0.2f * v, TanW = 1.0f,
            ColR = 0.2f + (0.7f * u), ColG = 0.15f + (0.75f * v), ColB = 0.3f + (0.5f * (1f - u)), ColA = 0.35f + (0.6f * v),
            Uv0X = u, Uv0Y = v, Uv0Z = 0.1f + (0.8f * u), Uv0W = 0.1f + (0.8f * v),
            Uv1X = (0.85f * u) + 0.05f, Uv1Y = (0.85f * v) + 0.1f, Uv1Z = 0.4f, Uv1W = 0.6f,
            Uv2X = 1.0f - u, Uv2Y = v, Uv2Z = 0.2f, Uv2W = 0.8f,
            Uv3X = u * 0.5f, Uv3Y = v * 0.5f, Uv3Z = 0.3f, Uv3W = 0.7f,
        };
    }

    public void Dispose()
    {
        _textures.Dispose();
        _comparisonSampler.Dispose();
        _sampler.Dispose();
        _rsState.Dispose();
        _vb.Dispose();
        _dsState.Dispose();
        _stagingDepth.Dispose();
        _dsv.Dispose();
        _depthTex.Dispose();
        for (var i = 0; i < MaxMrt; i++)
        {
            _stagingRt[i].Dispose();
            _rtv[i].Dispose();
            _rtTex[i].Dispose();
        }

        _context.Dispose();
        _device.Dispose();
    }
}
