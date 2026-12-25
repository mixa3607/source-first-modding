using Sfm.Common.Models;
using Sfm.ShaderVerifier.Models;
using Sfm.ShaderVerifier.Validation;
using Sfm.UnityShaderCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace Sfm.ShaderVerifier.Warp;

/// <summary>
/// Headless Direct3D 11 WARP black-box compute shader equivalence evaluator comparing
/// Original CS DXBC against Recompiled CS DXBC via dual pre-initialized UAVs and staging readbacks.
/// </summary>
internal sealed class ComputeWarpEvaluator : IDisposable
{
    private static readonly IReadOnlyDictionary<string, ShaderContractProperty> EmptyPropHints =
        new Dictionary<string, ShaderContractProperty>(StringComparer.Ordinal);

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11SamplerState _sampler;
    private readonly ID3D11SamplerState _comparisonSampler;
    private readonly ID3D11Query _pipeStatsQuery;
    private readonly ID3D11Buffer _counterStaging;
    private readonly SyntheticTextures _textures;
    private readonly SyntheticBuffers _buffers;

    public ComputeWarpEvaluator()
    {
        FeatureLevel[] featureLevels = [FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0];
        D3D11.D3D11CreateDevice(
            null,
            DriverType.Warp,
            DeviceCreationFlags.None,
            featureLevels,
            out _device,
            out _context).CheckError();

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

        _textures = new SyntheticTextures(_device, _context);
        _buffers = new SyntheticBuffers(_device);
    }

    public ComputeWarpEvalResult Evaluate(
        byte[] origCs,
        CompiledStageBindings origCsB,
        DxbcStageInfo origCsInfo,
        byte[] newCs,
        CompiledStageBindings newCsB,
        DxbcStageInfo newCsInfo,
        uint[]? explicitDispatch = null,
        int frames = 3)
    {
        try
        {
            if (!UavPairing.TryPairUavs(
                    origCsB,
                    origCsInfo.Reflection,
                    newCsB,
                    newCsInfo.Reflection,
                    out var pairedUavs,
                    out var pairErr))
            {
                return new ComputeWarpEvalResult { Ok = false, Error = pairErr };
            }

            if (pairedUavs.Count == 0)
                return new ComputeWarpEvalResult { Ok = false, Error = "Compute kernel declares no UAV outputs to verify." };

            var (gx, gy, gz) = ResolveDispatchDimensions(origCsInfo, pairedUavs, explicitDispatch);
            var sharedSrvFields = BuildSharedSrvStructFields(origCsB, origCsInfo, newCsB, newCsInfo);
            var computeHints = ProbeUniforms.BuildComputeDimensionHints();

            using var origShader = _device.CreateComputeShader(origCs);
            using var newShader = _device.CreateComputeShader(newCs);

            var preferIntRawSeed = origCsInfo.Reflection.HasInterlockedInstructions ||
                                   newCsInfo.Reflection.HasInterlockedInstructions;
            var uavAccs = UavComparisonAccumulator.CreateAll(pairedUavs, preferIntRawSeed);
            ulong csInvOrig = 0;
            ulong csInvNew = 0;

            for (var frame = 0; frame < frames; frame++)
            {
                var texelSizes = new Dictionary<string, float[]>(StringComparer.Ordinal);
                var origResolvedTextures = ResolveComputeTextures(origCsB, origCsInfo.Reflection, texelSizes);
                var newResolvedTextures = ResolveComputeTextures(newCsB, newCsInfo.Reflection, texelSizes);

                var env = ProbeUniforms.BuildLogicalUniforms(
                    frame,
                    EmptyPropHints,
                    ProbeMode.Default,
                    texelSizes,
                    computeHints);

                var origUavs = new List<SyntheticUavInstance>(pairedUavs.Count);
                var newUavs = new List<SyntheticUavInstance>(pairedUavs.Count);
                try
                {
                    foreach (var pair in pairedUavs)
                    {
                        origUavs.Add(_buffers.CreateUav(pair.LogicalName, frame, pair.OrigReflection, pair.EffectiveStructFields, preferIntegerRawSeed: preferIntRawSeed));
                        newUavs.Add(_buffers.CreateUav(pair.LogicalName, frame, pair.NewReflection, pair.EffectiveStructFields, preferIntegerRawSeed: preferIntRawSeed));
                    }

                    var (origReadbacks, origStats) = DispatchOne(
                        origShader, origCsB, origCsInfo.Reflection, origResolvedTextures,
                        origUavs, pairedUavs, isOrig: true, sharedSrvFields, env, frame, gx, gy, gz);

                    var (newReadbacks, newStats) = DispatchOne(
                        newShader, newCsB, newCsInfo.Reflection, newResolvedTextures,
                        newUavs, pairedUavs, isOrig: false, sharedSrvFields, env, frame, gx, gy, gz);

                    csInvOrig += origStats.CSInvocations;
                    csInvNew += newStats.CSInvocations;

                    for (var i = 0; i < pairedUavs.Count; i++)
                    {
                        uavAccs[i].Accumulate(
                            origUavs[i].SeedBytes,
                            origReadbacks[i].Data,
                            newReadbacks[i].Data,
                            origReadbacks[i].Counter,
                            newReadbacks[i].Counter);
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

            var diffs = uavAccs.Select(a => a.FinalizeReport()).ToList();
            var allUavsOk = diffs.All(d => d.Ok);
            var totalModOrig = diffs.Sum(d => d.ModifiedOrig);
            var totalModNew = diffs.Sum(d => d.ModifiedNew);
            var modifiedOk = (totalModOrig > 0 && totalModNew > 0) ||
                             (csInvOrig > 0 && csInvNew > 0 && totalModOrig == 0 && totalModNew == 0);

            var ok = allUavsOk && modifiedOk;
            string? err = null;
            if (!allUavsOk)
            {
                var failed = string.Join(", ", diffs.Where(d => !d.Ok).Select(d => d.Name));
                err = $"Compute UAV mismatch: {failed}";
            }
            else if (!modifiedOk)
            {
                err = $"Compute UAV modification mismatch (origModified={totalModOrig}, newModified={totalModNew}, csInvOrig={csInvOrig}, csInvNew={csInvNew})";
            }

            return new ComputeWarpEvalResult
            {
                Ok = ok,
                Error = err,
                CsInvocationsOrig = csInvOrig,
                CsInvocationsNew = csInvNew,
                UavDiffs = diffs,
            };
        }
        catch (Exception ex)
        {
            return new ComputeWarpEvalResult { Ok = false, Error = ex.Message };
        }
    }

    private ((byte[] Data, uint? Counter)[] Readbacks, QueryDataPipelineStatistics Stats) DispatchOne(
        ID3D11ComputeShader shader,
        CompiledStageBindings bindings,
        StageReflectionInfo refl,
        Dictionary<int, ID3D11ShaderResourceView> resolvedTextures,
        List<SyntheticUavInstance> uavs,
        List<PairedUavSpec> pairedUavs,
        bool isOrig,
        Dictionary<string, IReadOnlyList<ReflectedBufferField>> sharedSrvFields,
        Dictionary<string, float[]> env,
        int frameIdx,
        uint gx,
        uint gy,
        uint gz)
    {
        var tempBufs = new List<ID3D11Buffer>();

        try
        {
            _context.CSSetShader(shader);

            // 1. Constant buffers
            foreach (var cb in bindings.ConstantBuffers.Values)
            {
                if (cb.Slot is < 0 or > 13)
                    continue;

                var raw = ProbeUniforms.BuildConstantBufferBytes(cb, refl, env, EmptyPropHints, ProbeMode.Default);
                var buf = _device.CreateBuffer(raw, BindFlags.ConstantBuffer);
                tempBufs.Add(buf);
                _context.CSSetConstantBuffer((uint)cb.Slot, buf);
            }

            // 2. Samplers
            var boundSamplers = new HashSet<int>();
            foreach (var (sSlot, isComparison) in refl.SamplerIsComparison)
            {
                if (sSlot is < 0 or > 15)
                    continue;

                _context.CSSetSampler((uint)sSlot, isComparison ? _comparisonSampler : _sampler);
                boundSamplers.Add(sSlot);
            }

            // 3. SRVs (Textures and Buffers across slots 0..127)
            var bufferNameBySlot = new Dictionary<int, string>();
            foreach (var b in bindings.Buffers)
            {
                if (b.Slot is >= 0 and <= 127)
                    bufferNameBySlot[b.Slot] = b.Name;
            }

            var boundSrvs = new HashSet<int>();
            foreach (var (slot, srvRefl) in refl.Srvs)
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
                    _context.CSSetShaderResource((uint)slot, bufEntry.Srv);
                    boundSrvs.Add(slot);
                }
                else if (resolvedTextures.TryGetValue(slot, out var texSrv))
                {
                    _context.CSSetShaderResource((uint)slot, texSrv);
                    boundSrvs.Add(slot);
                }
            }

            foreach (var tex in bindings.Textures)
            {
                if (tex.TSlot is < 0 or > 127)
                    continue;

                if (!boundSrvs.Contains(tex.TSlot) && resolvedTextures.TryGetValue(tex.TSlot, out var texSrv))
                {
                    _context.CSSetShaderResource((uint)tex.TSlot, texSrv);
                    boundSrvs.Add(tex.TSlot);
                }

                var sSlot = tex.SSlot is >= 0 and <= 15 ? tex.SSlot : tex.TSlot;
                if (sSlot is >= 0 and <= 15 && boundSamplers.Add(sSlot))
                    _context.CSSetSampler((uint)sSlot, _sampler);
            }

            // 4. UAVs
            var maxSlot = pairedUavs.Max(p => isOrig ? p.OrigSlot : p.NewSlot);
            var uavArray = new ID3D11UnorderedAccessView[maxSlot + 1];
            var initCounts = new uint[maxSlot + 1];
            Array.Fill(initCounts, SyntheticBuffers.KeepCounterSentinel);

            for (var i = 0; i < uavs.Count; i++)
            {
                var slot = isOrig ? pairedUavs[i].OrigSlot : pairedUavs[i].NewSlot;
                uavArray[slot] = uavs[i].Uav;
                initCounts[slot] = uavs[i].InitialCount;
            }

            _context.CSSetUnorderedAccessViews(0, uavArray, initCounts);

            // 5. Dispatch with PipelineStatistics query
            _context.Begin(_pipeStatsQuery);
            _context.Dispatch(gx, gy, gz);
            _context.End(_pipeStatsQuery);

            QueryDataPipelineStatistics stats;
            while (!_context.GetData(_pipeStatsQuery, out stats))
            {
            }

            // 6. Read back all UAVs and structure counters
            var readbacks = new (byte[] Data, uint? Counter)[uavs.Count];
            for (var i = 0; i < uavs.Count; i++)
            {
                var data = _buffers.ReadBackUav(_context, uavs[i], _counterStaging, out var counter);
                readbacks[i] = (data, counter);
            }

            return (readbacks, stats);
        }
        finally
        {
            _context.ClearState();
            foreach (var buf in tempBufs)
                buf.Dispose();
        }
    }

    private Dictionary<int, ID3D11ShaderResourceView> ResolveComputeTextures(
        CompiledStageBindings bindings,
        StageReflectionInfo refl,
        Dictionary<string, float[]> texelSizes)
    {
        var map = new Dictionary<int, ID3D11ShaderResourceView>();
        var texNameBySlot = new Dictionary<int, string>();
        foreach (var tex in bindings.Textures)
        {
            if (tex.TSlot is >= 0 and <= 127)
                texNameBySlot[tex.TSlot] = tex.Name;
        }

        foreach (var (slot, srvRefl) in refl.Srvs)
        {
            if (slot is < 0 or > 127 || srvRefl.IsBuffer)
                continue;

            var logicalName = texNameBySlot.TryGetValue(slot, out var contractName)
                ? contractName
                : !string.IsNullOrEmpty(srvRefl.ReflectedName)
                    ? srvRefl.ReflectedName
                    : $"t{slot}";

            var entry = _textures.GetOrCreate(logicalName, srvRefl.Dimension, srvRefl.ReturnType, srvRefl.NumSamplesOrStride);
            map[slot] = entry.Srv;
            texelSizes[logicalName + "_TexelSize"] = entry.ToTexelSize();
        }

        return map;
    }

    private static (uint Gx, uint Gy, uint Gz) ResolveDispatchDimensions(
        DxbcStageInfo csInfo,
        List<PairedUavSpec> pairedUavs,
        uint[]? explicitDispatch)
    {
        if (explicitDispatch is { Length: 3 })
        {
            return (
                Math.Max(1u, explicitDispatch[0]),
                Math.Max(1u, explicitDispatch[1]),
                Math.Max(1u, explicitDispatch[2]));
        }

        var tx = Math.Max(1u, csInfo.ThreadGroupSize.X);
        var ty = Math.Max(1u, csInfo.ThreadGroupSize.Y);
        var tz = Math.Max(1u, csInfo.ThreadGroupSize.Z);

        var has3D = pairedUavs.Any(u => !u.OrigReflection.IsBuffer && u.OrigReflection.Dimension == ShaderResourceViewDimension.Texture3D);
        var has2D = pairedUavs.Any(u => !u.OrigReflection.IsBuffer &&
                                        u.OrigReflection.Dimension is ShaderResourceViewDimension.Texture2D or ShaderResourceViewDimension.Texture2DArray);

        if (has3D || tz > 1)
        {
            return (
                Math.Clamp(CeilDiv(16u, tx), 2u, 8u),
                Math.Clamp(CeilDiv(16u, ty), 2u, 8u),
                Math.Clamp(CeilDiv(16u, tz), 2u, 8u));
        }

        if (has2D || ty > 1)
        {
            return (
                Math.Clamp(CeilDiv(64u, tx), 2u, 16u),
                Math.Clamp(CeilDiv(64u, ty), 2u, 16u),
                1u);
        }

        return (Math.Clamp(CeilDiv(256u, tx), 2u, 16u), 1u, 1u);
    }

    private static uint CeilDiv(uint a, uint b) => (a + b - 1u) / b;

    private static Dictionary<string, IReadOnlyList<ReflectedBufferField>> BuildSharedSrvStructFields(
        CompiledStageBindings origB,
        DxbcStageInfo origInfo,
        CompiledStageBindings newB,
        DxbcStageInfo newInfo)
    {
        var map = new Dictionary<string, IReadOnlyList<ReflectedBufferField>>(StringComparer.Ordinal);
        Collect(newB, newInfo, map);
        Collect(origB, origInfo, map);
        return map;

        static void Collect(
            CompiledStageBindings bindings,
            DxbcStageInfo info,
            Dictionary<string, IReadOnlyList<ReflectedBufferField>> target)
        {
            var nameBySlot = new Dictionary<int, string>();
            foreach (var b in bindings.Buffers)
                nameBySlot[b.Slot] = b.Name;

            foreach (var (slot, srv) in info.Reflection.Srvs)
            {
                if (srv.StructFields is not { Count: > 0 })
                    continue;
                var logicalName = nameBySlot.TryGetValue(slot, out var n)
                    ? n
                    : !string.IsNullOrEmpty(srv.ReflectedName)
                        ? srv.ReflectedName
                        : $"t{slot}";
                target.TryAdd(logicalName, srv.StructFields);
            }
        }
    }

    public void Dispose()
    {
        _buffers.Dispose();
        _textures.Dispose();
        _counterStaging.Dispose();
        _pipeStatsQuery.Dispose();
        _comparisonSampler.Dispose();
        _sampler.Dispose();
        _context.Dispose();
        _device.Dispose();
    }
}
