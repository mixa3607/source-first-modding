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

internal enum PipelineStage
{
    Vertex,
    Hull,
    Domain,
    Geometry,
    Pixel,
    Compute,
}

internal readonly record struct StageSlice(
    byte[] Dxbc,
    CompiledStageBindings Bindings,
    DxbcStageInfo Info);

internal sealed record GraphicsPipelineInput(
    StageSlice Vs,
    StageSlice Ps,
    StageSlice? Hs = null,
    StageSlice? Ds = null,
    StageSlice? Gs = null);

/// <summary>
/// Headless Direct3D 11 WARP black-box pixel, MRT (RT0..RT3), depth (D32_FLOAT),
/// optional HS/DS/GS, PipelineStatistics, and PS UAV equivalence evaluator
/// comparing Original DXBC against Recompiled DXBC.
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
    private readonly ID3D11Buffer _quadPatchVb;
    private readonly uint _quadPatchVertexCount;
    private readonly ID3D11Buffer _triAdjVb;
    private readonly uint _triAdjVertexCount;
    private readonly ID3D11RasterizerState _rsState;
    private readonly ID3D11SamplerState _sampler;
    private readonly ID3D11SamplerState _comparisonSampler;
    private readonly ID3D11Query _pipeStatsQuery;
    private readonly ID3D11Buffer _counterStaging;
    private readonly SyntheticTextures _textures;
    private readonly SyntheticBuffers _buffers;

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

        _pipeStatsQuery = _device.CreateQuery(new QueryDescription(QueryType.PipelineStatistics));
        _counterStaging = _device.CreateBuffer(new BufferDescription(
            16,
            BindFlags.None,
            ResourceUsage.Staging,
            CpuAccessFlags.Read));

        var verts = BuildVertexGrid(4);
        _vertexCount = (uint)verts.Length;
        _vb = _device.CreateBuffer(verts, BindFlags.VertexBuffer);

        var quadVerts = BuildQuadPatchGrid(4);
        _quadPatchVertexCount = (uint)quadVerts.Length;
        _quadPatchVb = _device.CreateBuffer(quadVerts, BindFlags.VertexBuffer);

        var adjVerts = BuildTriangleAdjacencyGrid(4);
        _triAdjVertexCount = (uint)adjVerts.Length;
        _triAdjVb = _device.CreateBuffer(adjVerts, BindFlags.VertexBuffer);

        _textures = new SyntheticTextures(_device, _context);
        _buffers = new SyntheticBuffers(_device);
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
        int frames = 4) =>
        Evaluate(
            new GraphicsPipelineInput(
                new StageSlice(origVs, origVsB, origVsInfo),
                new StageSlice(origPs, origPsB, origPsInfo)),
            new GraphicsPipelineInput(
                new StageSlice(newVs, newVsB, newVsInfo),
                new StageSlice(newPs, newPsB, newPsInfo)),
            propHints,
            frames);

    public WarpEvalResult Evaluate(
        GraphicsPipelineInput orig,
        GraphicsPipelineInput candidate,
        IReadOnlyDictionary<string, ShaderContractProperty> propHints,
        int frames = 4)
    {
        try
        {
            var targets = Math.Max(
                DxbcReflectionInspector.CountPixelTargets(orig.Ps.Info.Outputs),
                DxbcReflectionInspector.CountPixelTargets(candidate.Ps.Info.Outputs));

            if (!UavPairing.TryPairUavs(
                    orig.Ps.Bindings,
                    orig.Ps.Info.Reflection,
                    candidate.Ps.Bindings,
                    candidate.Ps.Info.Reflection,
                    out var pairedPsUavs,
                    out var uavPairErr))
            {
                return new WarpEvalResult { Ok = false, TargetCount = targets, Error = uavPairErr };
            }

            var sharedSrvFields = BuildSharedSrvStructFields(orig, candidate);

            using var origVsShader = _device.CreateVertexShader(orig.Vs.Dxbc);
            using var origPsShader = _device.CreatePixelShader(orig.Ps.Dxbc);
            using var origHsShader = orig.Hs is { Dxbc.Length: > 0 } ? _device.CreateHullShader(orig.Hs.Value.Dxbc) : null;
            using var origDsShader = orig.Ds is { Dxbc.Length: > 0 } ? _device.CreateDomainShader(orig.Ds.Value.Dxbc) : null;
            using var origGsShader = orig.Gs is { Dxbc.Length: > 0 } ? _device.CreateGeometryShader(orig.Gs.Value.Dxbc) : null;
            using var origLayout = CreateInputLayoutForVs(orig.Vs.Dxbc, orig.Vs.Info.Inputs);

            using var newVsShader = _device.CreateVertexShader(candidate.Vs.Dxbc);
            using var newPsShader = _device.CreatePixelShader(candidate.Ps.Dxbc);
            using var newHsShader = candidate.Hs is { Dxbc.Length: > 0 } ? _device.CreateHullShader(candidate.Hs.Value.Dxbc) : null;
            using var newDsShader = candidate.Ds is { Dxbc.Length: > 0 } ? _device.CreateDomainShader(candidate.Ds.Value.Dxbc) : null;
            using var newGsShader = candidate.Gs is { Dxbc.Length: > 0 } ? _device.CreateGeometryShader(candidate.Gs.Value.Dxbc) : null;
            using var newLayout = CreateInputLayoutForVs(candidate.Vs.Dxbc, candidate.Vs.Info.Inputs);

            var origShaders = new CompiledPipelineShaders(origVsShader, origHsShader, origDsShader, origGsShader, origPsShader, origLayout);
            var newShaders = new CompiledPipelineShaders(newVsShader, newHsShader, newDsShader, newGsShader, newPsShader, newLayout);

            (FrameComparisonAccumulator Acc, List<UavComparisonAccumulator> UavAccs) RunTier(
                ProbeMode mode,
                string modeName,
                int frameCount)
            {
                var tierAcc = new FrameComparisonAccumulator(RtWidth, RtHeight, Sentinel, targets);
                tierAcc.SetProbeMode(modeName);
                var tierUavAccs = UavComparisonAccumulator.CreateAll(pairedPsUavs);
                for (var frame = 0; frame < frameCount; frame++)
                    RunProbeFrame(tierAcc, tierUavAccs, orig, origShaders, candidate, newShaders, pairedPsUavs, sharedSrvFields, propHints, frame, mode, targets);
                return (tierAcc, tierUavAccs);
            }

            var (acc, uavAccs) = RunTier(ProbeMode.Default, "default", frames);

            // Sparse-coverage bonus: when Default renders < 64 active pixels and > 50% of PS invocations were clipped,
            // add 1 ZeroFallback frame to get richer pixel coverage.
            if (acc.Result.ActivePixelsOrig > 0 &&
                acc.Result.ActivePixelsOrig < 64 &&
                acc.Result.PsInvocationsOrig > 0 &&
                (ulong)acc.Result.ActivePixelsOrig < acc.Result.PsInvocationsOrig / 2)
            {
                RunProbeFrame(
                    acc, uavAccs, orig, origShaders, candidate, newShaders, pairedPsUavs, sharedSrvFields,
                    propHints, frameIdx: 0, ProbeMode.ZeroFallback, targets);
                acc.SetProbeMode("default+zero");
            }

            if (acc.Result.ActivePixelsOrig == 0 &&
                acc.Result.ActivePixelsNew == 0 &&
                acc.Result.DiscardMismatches == 0)
            {
                var (zeroAcc, zeroUavs) = RunTier(ProbeMode.ZeroFallback, "zero", frameCount: 2);
                if (zeroAcc.Result.ActivePixelsOrig > 0 ||
                    zeroAcc.Result.ActivePixelsNew > 0 ||
                    zeroAcc.Result.DiscardMismatches > 0)
                {
                    acc = zeroAcc;
                    uavAccs = zeroUavs;
                }
                else
                {
                    var (negAcc, negUavs) = RunTier(ProbeMode.NegativeFallback, "negative", frameCount: 2);
                    if (negAcc.Result.ActivePixelsOrig > 0 ||
                        negAcc.Result.ActivePixelsNew > 0 ||
                        negAcc.Result.DiscardMismatches > 0)
                    {
                        acc = negAcc;
                        uavAccs = negUavs;
                    }
                    else if (acc.Result.PsInvocationsOrig == 0 && negAcc.Result.PsInvocationsOrig > 0)
                    {
                        acc = negAcc;
                        uavAccs = negUavs;
                    }
                }
            }

            if (uavAccs.Count > 0)
                acc.SetUavDiffs(uavAccs.Select(u => u.FinalizeReport()).ToList());

            var origUsesTransform = ProbeUniforms.UsesTransformMatrix(
                orig.Vs.Bindings,
                orig.Ds?.Bindings,
                orig.Gs?.Bindings);
            return acc.Finalize(origUsesTransform);
        }
        catch (Exception ex)
        {
            return new WarpEvalResult { Ok = false, Error = ex.Message };
        }
    }

    private void RunProbeFrame(
        FrameComparisonAccumulator targetAcc,
        List<UavComparisonAccumulator> uavAccs,
        GraphicsPipelineInput orig,
        CompiledPipelineShaders origShaders,
        GraphicsPipelineInput candidate,
        CompiledPipelineShaders newShaders,
        List<PairedUavSpec> pairedPsUavs,
        Dictionary<string, IReadOnlyList<ReflectedBufferField>> sharedSrvFields,
        IReadOnlyDictionary<string, ShaderContractProperty> propHints,
        int frameIdx,
        ProbeMode probeMode,
        int targets)
    {
        // Resolve all textures across BOTH orig and candidate BEFORE building CBs so dynamic *_TexelSize is exact
        // and any MSAA RTV initialization finishes before the main draw state is bound.
        var texelSizes = new Dictionary<string, float[]>(StringComparer.Ordinal);
        var origResolvedTextures = ResolvePipelineTextures(orig, texelSizes);
        var newResolvedTextures = ResolvePipelineTextures(candidate, texelSizes);

        var env = ProbeUniforms.BuildLogicalUniforms(frameIdx, propHints, probeMode, texelSizes);

        var preferIntRawSeed = orig.Ps.Info.Reflection.HasInterlockedInstructions ||
                               candidate.Ps.Info.Reflection.HasInterlockedInstructions;
        var origUavs = new List<SyntheticUavInstance>(pairedPsUavs.Count);
        var newUavs = new List<SyntheticUavInstance>(pairedPsUavs.Count);
        try
        {
            foreach (var pair in pairedPsUavs)
            {
                origUavs.Add(_buffers.CreateUav(pair.LogicalName, frameIdx, pair.OrigReflection, pair.EffectiveStructFields, preferIntegerRawSeed: preferIntRawSeed));
                newUavs.Add(_buffers.CreateUav(pair.LogicalName, frameIdx, pair.NewReflection, pair.EffectiveStructFields, preferIntegerRawSeed: preferIntRawSeed));
            }

            var origResult = RenderOne(
                orig, origShaders, origResolvedTextures, origUavs, pairedPsUavs, isOrig: true,
                sharedSrvFields, env, propHints, frameIdx, probeMode, targets);

            var newResult = RenderOne(
                candidate, newShaders, newResolvedTextures, newUavs, pairedPsUavs, isOrig: false,
                sharedSrvFields, env, propHints, frameIdx, probeMode, targets);

            targetAcc.Accumulate(origResult.Rts, origResult.Depth, newResult.Rts, newResult.Depth);
            targetAcc.RecordPipelineStats(
                origResult.Stats.CPrimitives,
                newResult.Stats.CPrimitives,
                origResult.Stats.PSInvocations,
                newResult.Stats.PSInvocations);

            for (var i = 0; i < pairedPsUavs.Count; i++)
            {
                uavAccs[i].Accumulate(
                    origUavs[i].SeedBytes,
                    origResult.UavReadbacks[i].Data,
                    newResult.UavReadbacks[i].Data,
                    origResult.UavReadbacks[i].Counter,
                    newResult.UavReadbacks[i].Counter);
            }
        }
        finally
        {
            foreach (var u in origUavs)
                u.Dispose();
            foreach (var u in newUavs)
                u.Dispose();
        }
    }

    private RenderOneResult RenderOne(
        GraphicsPipelineInput pipeline,
        CompiledPipelineShaders shaders,
        Dictionary<(PipelineStage Stage, int Slot), ID3D11ShaderResourceView> resolvedTextures,
        List<SyntheticUavInstance> psUavs,
        List<PairedUavSpec> pairedPsUavs,
        bool isOrig,
        Dictionary<string, IReadOnlyList<ReflectedBufferField>> sharedSrvFields,
        Dictionary<string, float[]> env,
        IReadOnlyDictionary<string, ShaderContractProperty> propHints,
        int frameIdx,
        ProbeMode probeMode,
        int targets)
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

            if (psUavs.Count > 0)
            {
                var slots = pairedPsUavs.Select(p => isOrig ? p.OrigSlot : p.NewSlot).ToList();
                var minSlot = slots.Min();
                var maxSlot = slots.Max();
                var uavStartSlot = (uint)Math.Max(targets, minSlot);
                var spanLen = Math.Max(1, maxSlot - (int)uavStartSlot + 1);
                var uavArray = new ID3D11UnorderedAccessView[spanLen];
                var initCounts = new uint[spanLen];
                Array.Fill(initCounts, SyntheticBuffers.KeepCounterSentinel);

                for (var i = 0; i < psUavs.Count; i++)
                {
                    var slot = slots[i];
                    var idx = slot - (int)uavStartSlot;
                    if (idx >= 0 && idx < spanLen)
                    {
                        uavArray[idx] = psUavs[i].Uav;
                        initCounts[idx] = psUavs[i].InitialCount;
                    }
                }

                _context.OMSetRenderTargetsAndUnorderedAccessViews(
                    activeRtvs,
                    _dsv,
                    uavStartSlot,
                    uavArray,
                    initCounts);
            }
            else
            {
                _context.OMSetRenderTargets(activeRtvs, _dsv);
            }

            _context.ClearDepthStencilView(_dsv, DepthStencilClearFlags.Depth, 1.0f, 0);
            _context.OMSetDepthStencilState(_dsState);
            _context.RSSetState(_rsState);
            _context.RSSetViewport(new Viewport(0, 0, RtWidth, RtHeight, 0, 1));

            _context.IASetInputLayout(shaders.Layout);
            var (topology, activeVb, activeVertexCount) = SelectGeometry(pipeline, shaders);
            _context.IASetVertexBuffer(0, activeVb, (uint)Unsafe.SizeOf<TestVertex>());
            _context.IASetPrimitiveTopology(topology);

            _context.VSSetShader(shaders.Vs);
            _context.HSSetShader(shaders.Hs);
            _context.DSSetShader(shaders.Ds);
            _context.GSSetShader(shaders.Gs);
            _context.PSSetShader(shaders.Ps);

            BindStageResources(PipelineStage.Vertex, pipeline.Vs, resolvedTextures, sharedSrvFields, env, propHints, frameIdx, probeMode, tempBufs);
            if (pipeline.Hs is { } hs)
                BindStageResources(PipelineStage.Hull, hs, resolvedTextures, sharedSrvFields, env, propHints, frameIdx, probeMode, tempBufs);
            if (pipeline.Ds is { } ds)
                BindStageResources(PipelineStage.Domain, ds, resolvedTextures, sharedSrvFields, env, propHints, frameIdx, probeMode, tempBufs);
            if (pipeline.Gs is { } gs)
                BindStageResources(PipelineStage.Geometry, gs, resolvedTextures, sharedSrvFields, env, propHints, frameIdx, probeMode, tempBufs);
            BindStageResources(PipelineStage.Pixel, pipeline.Ps, resolvedTextures, sharedSrvFields, env, propHints, frameIdx, probeMode, tempBufs);

            _context.Begin(_pipeStatsQuery);
            if (pipeline.Vs.Info.UsesInstanceId)
                _context.DrawInstanced(activeVertexCount, instanceCount: 4, startVertexLocation: 0, startInstanceLocation: 0);
            else
                _context.Draw(activeVertexCount, 0);
            _context.End(_pipeStatsQuery);

            QueryDataPipelineStatistics stats;
            while (!_context.GetData(_pipeStatsQuery, out stats))
            {
            }

            var rts = new float[targets][];
            for (var i = 0; i < targets; i++)
                rts[i] = ReadBackFloatTexture(_rtTex[i], _stagingRt[i], floatsPerPixel: 4);

            var depth = ReadBackFloatTexture(_depthTex, _stagingDepth, floatsPerPixel: 1);

            var uavReadbacks = new (byte[] Data, uint? Counter)[psUavs.Count];
            for (var i = 0; i < psUavs.Count; i++)
            {
                var data = _buffers.ReadBackUav(_context, psUavs[i], _counterStaging, out var counter);
                uavReadbacks[i] = (data, counter);
            }

            return new RenderOneResult(rts, depth, stats, uavReadbacks);
        }
        finally
        {
            _context.ClearState();
            foreach (var buf in tempBufs)
                buf.Dispose();
        }
    }

    private (PrimitiveTopology Topology, ID3D11Buffer Vb, uint VertexCount) SelectGeometry(
        GraphicsPipelineInput pipeline,
        CompiledPipelineShaders shaders)
    {
        if (shaders.Hs is not null && shaders.Ds is not null && pipeline.Hs is { } hs)
        {
            var cp = Math.Clamp((int)hs.Info.ControlPoints, 1, 32);
            var topology = cp switch
            {
                1 => PrimitiveTopology.PatchListWith1ControlPoints,
                3 => PrimitiveTopology.PatchListWith3ControlPoints,
                4 => PrimitiveTopology.PatchListWith4ControlPoints,
                _ => (PrimitiveTopology)((int)PrimitiveTopology.PatchListWith1ControlPoints + (cp - 1)),
            };
            return cp == 4
                ? (topology, _quadPatchVb, _quadPatchVertexCount)
                : (topology, _vb, _vertexCount);
        }

        if (shaders.Gs is not null && pipeline.Gs is { } gs)
        {
            var topology = gs.Info.InputPrimitive switch
            {
                InputPrimitive.Point => PrimitiveTopology.PointList,
                InputPrimitive.Line => PrimitiveTopology.LineList,
                InputPrimitive.LineAdjacency => PrimitiveTopology.LineListAdjacency,
                InputPrimitive.TriangleAdjacency => PrimitiveTopology.TriangleListAdjacency,
                _ => PrimitiveTopology.TriangleList,
            };
            return topology == PrimitiveTopology.TriangleListAdjacency
                ? (topology, _triAdjVb, _triAdjVertexCount)
                : (topology, _vb, _vertexCount);
        }

        return (PrimitiveTopology.TriangleList, _vb, _vertexCount);
    }

    private Dictionary<(PipelineStage Stage, int Slot), ID3D11ShaderResourceView> ResolvePipelineTextures(
        GraphicsPipelineInput pipeline,
        Dictionary<string, float[]> texelSizes)
    {
        var map = new Dictionary<(PipelineStage Stage, int Slot), ID3D11ShaderResourceView>();
        ResolveStageTextures(PipelineStage.Vertex, pipeline.Vs, map, texelSizes);
        if (pipeline.Hs is { } hs)
            ResolveStageTextures(PipelineStage.Hull, hs, map, texelSizes);
        if (pipeline.Ds is { } ds)
            ResolveStageTextures(PipelineStage.Domain, ds, map, texelSizes);
        if (pipeline.Gs is { } gs)
            ResolveStageTextures(PipelineStage.Geometry, gs, map, texelSizes);
        ResolveStageTextures(PipelineStage.Pixel, pipeline.Ps, map, texelSizes);
        return map;
    }

    private void ResolveStageTextures(
        PipelineStage stage,
        StageSlice slice,
        Dictionary<(PipelineStage Stage, int Slot), ID3D11ShaderResourceView> resolved,
        Dictionary<string, float[]> texelSizes)
    {
        var texNameBySlot = new Dictionary<int, string>();
        foreach (var tex in slice.Bindings.Textures)
        {
            if (tex.TSlot is >= 0 and <= 127)
                texNameBySlot[tex.TSlot] = tex.Name;
        }

        var handledSlots = new HashSet<int>();
        foreach (var (slot, srvRefl) in slice.Info.Reflection.Srvs)
        {
            if (slot is < 0 or > 127 || srvRefl.IsBuffer)
                continue;

            var logicalName = texNameBySlot.TryGetValue(slot, out var contractName)
                ? contractName
                : !string.IsNullOrEmpty(srvRefl.ReflectedName)
                    ? srvRefl.ReflectedName
                    : $"t{slot}";

            var entry = _textures.GetOrCreate(logicalName, srvRefl.Dimension, srvRefl.ReturnType, srvRefl.NumSamplesOrStride);
            resolved[(stage, slot)] = entry.Srv;
            texelSizes[logicalName + "_TexelSize"] = entry.ToTexelSize();
            handledSlots.Add(slot);
        }

        // Also resolve any contract-declared textures missing from stripped/unusual reflection.
        foreach (var tex in slice.Bindings.Textures)
        {
            if (tex.TSlot is < 0 or > 127 || handledSlots.Contains(tex.TSlot))
                continue;
            if (slice.Info.Reflection.Srvs.TryGetValue(tex.TSlot, out var refl) && refl.IsBuffer)
                continue;

            var entry = _textures.GetOrCreate(tex.Name, ShaderResourceViewDimension.Texture2D);
            resolved[(stage, tex.TSlot)] = entry.Srv;
            texelSizes[tex.Name + "_TexelSize"] = entry.ToTexelSize();
        }
    }

    private void BindStageResources(
        PipelineStage stage,
        StageSlice slice,
        Dictionary<(PipelineStage Stage, int Slot), ID3D11ShaderResourceView> resolvedTextures,
        Dictionary<string, IReadOnlyList<ReflectedBufferField>> sharedSrvFields,
        Dictionary<string, float[]> env,
        IReadOnlyDictionary<string, ShaderContractProperty> propHints,
        int frameIdx,
        ProbeMode probeMode,
        List<ID3D11Buffer> tempBufs)
    {
        // 1. Constant buffers
        foreach (var cb in slice.Bindings.ConstantBuffers.Values)
        {
            if (cb.Slot is < 0 or > 13)
                continue;

            var raw = ProbeUniforms.BuildConstantBufferBytes(cb, slice.Info.Reflection, env, propHints, probeMode);
            var buf = _device.CreateBuffer(raw, BindFlags.ConstantBuffer);
            tempBufs.Add(buf);
            SetStageConstantBuffer(stage, (uint)cb.Slot, buf);
        }

        // 2. Samplers (comparison + regular)
        var boundSamplers = new HashSet<int>();
        foreach (var (sSlot, isComparison) in slice.Info.Reflection.SamplerIsComparison)
        {
            if (sSlot is < 0 or > 15)
                continue;

            SetStageSampler(stage, (uint)sSlot, isComparison ? _comparisonSampler : _sampler);
            boundSamplers.Add(sSlot);
        }

        // 3. SRVs (Textures and Buffers across slots 0..127)
        var bufferNameBySlot = new Dictionary<int, string>();
        foreach (var b in slice.Bindings.Buffers)
        {
            if (b.Slot is >= 0 and <= 127)
                bufferNameBySlot[b.Slot] = b.Name;
        }

        var boundSrvs = new HashSet<int>();
        foreach (var (slot, srvRefl) in slice.Info.Reflection.Srvs)
        {
            if (slot is < 0 or > 127)
                continue;

            if (srvRefl.IsBuffer)
            {
                var logicalName = bufferNameBySlot.TryGetValue(slot, out var contractName)
                    ? contractName
                    : !string.IsNullOrEmpty(srvRefl.ReflectedName)
                        ? srvRefl.ReflectedName
                        : $"t{slot}";

                sharedSrvFields.TryGetValue(logicalName, out var sharedFields);
                var bufEntry = _buffers.GetOrCreateBufferSrv(logicalName, frameIdx, srvRefl, sharedFields);
                SetStageShaderResource(stage, (uint)slot, bufEntry.Srv);
                boundSrvs.Add(slot);
            }
            else if (resolvedTextures.TryGetValue((stage, slot), out var texSrv))
            {
                SetStageShaderResource(stage, (uint)slot, texSrv);
                boundSrvs.Add(slot);
            }
        }

        // Bind any remaining contract textures & default samplers for texture slots.
        foreach (var tex in slice.Bindings.Textures)
        {
            if (tex.TSlot is < 0 or > 127)
                continue;

            if (!boundSrvs.Contains(tex.TSlot) && resolvedTextures.TryGetValue((stage, tex.TSlot), out var texSrv))
            {
                SetStageShaderResource(stage, (uint)tex.TSlot, texSrv);
                boundSrvs.Add(tex.TSlot);
            }

            var sSlot = tex.SSlot is >= 0 and <= 15 ? tex.SSlot : tex.TSlot;
            if (sSlot is >= 0 and <= 15 && boundSamplers.Add(sSlot))
                SetStageSampler(stage, (uint)sSlot, _sampler);
        }
    }

    private void SetStageConstantBuffer(PipelineStage stage, uint slot, ID3D11Buffer buffer)
    {
        switch (stage)
        {
            case PipelineStage.Vertex: _context.VSSetConstantBuffer(slot, buffer); break;
            case PipelineStage.Hull: _context.HSSetConstantBuffer(slot, buffer); break;
            case PipelineStage.Domain: _context.DSSetConstantBuffer(slot, buffer); break;
            case PipelineStage.Geometry: _context.GSSetConstantBuffer(slot, buffer); break;
            case PipelineStage.Pixel: _context.PSSetConstantBuffer(slot, buffer); break;
            case PipelineStage.Compute: _context.CSSetConstantBuffer(slot, buffer); break;
        }
    }

    private void SetStageShaderResource(PipelineStage stage, uint slot, ID3D11ShaderResourceView srv)
    {
        switch (stage)
        {
            case PipelineStage.Vertex: _context.VSSetShaderResource(slot, srv); break;
            case PipelineStage.Hull: _context.HSSetShaderResource(slot, srv); break;
            case PipelineStage.Domain: _context.DSSetShaderResource(slot, srv); break;
            case PipelineStage.Geometry: _context.GSSetShaderResource(slot, srv); break;
            case PipelineStage.Pixel: _context.PSSetShaderResource(slot, srv); break;
            case PipelineStage.Compute: _context.CSSetShaderResource(slot, srv); break;
        }
    }

    private void SetStageSampler(PipelineStage stage, uint slot, ID3D11SamplerState sampler)
    {
        switch (stage)
        {
            case PipelineStage.Vertex: _context.VSSetSampler(slot, sampler); break;
            case PipelineStage.Hull: _context.HSSetSampler(slot, sampler); break;
            case PipelineStage.Domain: _context.DSSetSampler(slot, sampler); break;
            case PipelineStage.Geometry: _context.GSSetSampler(slot, sampler); break;
            case PipelineStage.Pixel: _context.PSSetSampler(slot, sampler); break;
            case PipelineStage.Compute: _context.CSSetSampler(slot, sampler); break;
        }
    }

    private static Dictionary<string, IReadOnlyList<ReflectedBufferField>> BuildSharedSrvStructFields(
        GraphicsPipelineInput orig,
        GraphicsPipelineInput candidate)
    {
        var map = new Dictionary<string, IReadOnlyList<ReflectedBufferField>>(StringComparer.Ordinal);
        CollectSrvFields(candidate, map);
        CollectSrvFields(orig, map);
        return map;
    }

    private static void CollectSrvFields(
        GraphicsPipelineInput pipeline,
        Dictionary<string, IReadOnlyList<ReflectedBufferField>> map)
    {
        StageSlice?[] slices = [pipeline.Vs, pipeline.Hs, pipeline.Ds, pipeline.Gs, pipeline.Ps];
        foreach (var slice in slices)
        {
            if (slice is null)
                continue;

            var nameBySlot = new Dictionary<int, string>();
            foreach (var b in slice.Value.Bindings.Buffers)
                nameBySlot[b.Slot] = b.Name;

            foreach (var (slot, srv) in slice.Value.Info.Reflection.Srvs)
            {
                if (srv.StructFields is not { Count: > 0 })
                    continue;

                var logicalName = nameBySlot.TryGetValue(slot, out var n)
                    ? n
                    : !string.IsNullOrEmpty(srv.ReflectedName)
                        ? srv.ReflectedName
                        : $"t{slot}";
                map.TryAdd(logicalName, srv.StructFields);
            }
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

    private static TestVertex[] BuildQuadPatchGrid(int n)
    {
        var list = new List<TestVertex>(n * n * 4);
        for (var iy = 0; iy < n; iy++)
        {
            for (var ix = 0; ix < n; ix++)
            {
                list.Add(MakeVertex(ix, iy, n));
                list.Add(MakeVertex(ix + 1, iy, n));
                list.Add(MakeVertex(ix + 1, iy + 1, n));
                list.Add(MakeVertex(ix, iy + 1, n));
            }
        }

        return [.. list];
    }

    private static TestVertex[] BuildTriangleAdjacencyGrid(int n)
    {
        var list = new List<TestVertex>(n * n * 12);
        for (var iy = 0; iy < n; iy++)
        {
            for (var ix = 0; ix < n; ix++)
            {
                var v00 = MakeVertex(ix, iy, n);
                var v10 = MakeVertex(ix + 1, iy, n);
                var v01 = MakeVertex(ix, iy + 1, n);
                var v11 = MakeVertex(ix + 1, iy + 1, n);

                // Triangle 1: (v00, v10, v11) with adjacent neighbors
                var adj01 = MakeVertex(ix, Math.Max(0, iy - 1), n);
                var adj12 = MakeVertex(Math.Min(n, ix + 2), iy + 1, n);
                list.Add(v00);
                list.Add(adj01);
                list.Add(v10);
                list.Add(adj12);
                list.Add(v11);
                list.Add(v01);

                // Triangle 2: (v00, v11, v01) with adjacent neighbors
                var adj20 = MakeVertex(Math.Max(0, ix - 1), iy, n);
                var adj11 = MakeVertex(ix + 1, Math.Min(n, iy + 2), n);
                list.Add(v00);
                list.Add(v10);
                list.Add(v11);
                list.Add(adj11);
                list.Add(v01);
                list.Add(adj20);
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
        _buffers.Dispose();
        _textures.Dispose();
        _counterStaging.Dispose();
        _pipeStatsQuery.Dispose();
        _comparisonSampler.Dispose();
        _sampler.Dispose();
        _rsState.Dispose();
        _triAdjVb.Dispose();
        _quadPatchVb.Dispose();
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

    private sealed record CompiledPipelineShaders(
        ID3D11VertexShader Vs,
        ID3D11HullShader? Hs,
        ID3D11DomainShader? Ds,
        ID3D11GeometryShader? Gs,
        ID3D11PixelShader Ps,
        ID3D11InputLayout? Layout);

    private sealed record RenderOneResult(
        float[][] Rts,
        float[] Depth,
        QueryDataPipelineStatistics Stats,
        (byte[] Data, uint? Counter)[] UavReadbacks);
}
