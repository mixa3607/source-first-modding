using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Sfm.ShaderVerifier.Validation;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Sfm.ShaderVerifier.Warp;

internal readonly record struct SyntheticBufferSrvEntry(
    ID3D11Buffer Buffer,
    ID3D11ShaderResourceView Srv);

internal sealed class SyntheticUavInstance : IDisposable
{
    public required ID3D11Resource Resource { get; init; }

    public required ID3D11UnorderedAccessView Uav { get; init; }

    public required byte[] SeedBytes { get; init; }

    public required ReflectedUavBinding Reflection { get; init; }

    public required uint Stride { get; init; }

    public required int Width { get; init; }

    public required int Height { get; init; }

    public required int DepthOrSlices { get; init; }

    public required uint InitialCount { get; init; }

    public void Dispose()
    {
        Uav.Dispose();
        Resource.Dispose();
    }
}

internal sealed class SyntheticBuffers : IDisposable
{
    public const int DefaultBufferElements = 1024;
    public const int DefaultTex1DSize = 64;
    public const int DefaultTex2DSize = 64;
    public const int DefaultTex2DArraySlices = 4;
    public const int DefaultTex3DSize = 16;
    public const uint KeepCounterSentinel = 0xFFFFFFFFu;

    private readonly ID3D11Device _device;
    private readonly Dictionary<string, SyntheticBufferSrvEntry> _srvCache = new(StringComparer.Ordinal);

    public SyntheticBuffers(ID3D11Device device)
    {
        _device = device;
    }

    public SyntheticBufferSrvEntry GetOrCreateBufferSrv(
        string logicalName,
        int probeFrame,
        ReflectedSrvBinding reflected,
        IReadOnlyList<ReflectedBufferField>? structFieldsOverride = null,
        int elementCount = DefaultBufferElements)
    {
        var effectiveFields = structFieldsOverride is { Count: > 0 } ? structFieldsOverride : reflected.StructFields;
        var fieldsSig = ComputeFieldsSignature(effectiveFields);
        var cacheKey =
            $"{logicalName}|f{probeFrame}|t{(int)reflected.InputType}|r{(int)reflected.ReturnType}|" +
            $"s{reflected.NumSamplesOrStride}|c{reflected.ComponentCount}|n{elementCount}|fs{fieldsSig}";

        if (_srvCache.TryGetValue(cacheKey, out var cached))
            return cached;

        SyntheticBufferSrvEntry created;
        if (reflected.InputType == ShaderInputType.Structured)
        {
            var stride = Math.Max(4u, reflected.NumSamplesOrStride);
            var initBytes = GenerateBufferBytes(logicalName, probeFrame, stride, elementCount, effectiveFields);
            var desc = new BufferDescription(
                (uint)initBytes.Length,
                BindFlags.ShaderResource,
                ResourceUsage.Immutable,
                CpuAccessFlags.None,
                ResourceOptionFlags.BufferStructured,
                structureByteStride: stride);
            var buffer = CreateBufferWithData(desc, initBytes);
            var srvDesc = new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = ShaderResourceViewDimension.Buffer,
                Buffer = new BufferShaderResourceView
                {
                    FirstElement = 0,
                    NumElements = (uint)elementCount,
                },
            };
            var srv = _device.CreateShaderResourceView(buffer, srvDesc);
            created = new SyntheticBufferSrvEntry(buffer, srv);
        }
        else if (reflected.InputType == ShaderInputType.ByteAddress)
        {
            var dwordCount = elementCount * 4; // 4096 dwords = 16 KB
            var initBytes = GenerateBufferBytes(logicalName, probeFrame, stride: 16u, elementCount, structFields: null);
            var desc = new BufferDescription(
                (uint)initBytes.Length,
                BindFlags.ShaderResource,
                ResourceUsage.Immutable,
                CpuAccessFlags.None,
                ResourceOptionFlags.BufferAllowRawViews,
                structureByteStride: 0);
            var buffer = CreateBufferWithData(desc, initBytes);
            var srvDesc = new ShaderResourceViewDescription
            {
                Format = Format.R32_Typeless,
                ViewDimension = ShaderResourceViewDimension.BufferExtended,
                BufferEx = new BufferExtendedShaderResourceView
                {
                    FirstElement = 0,
                    NumElements = (uint)dwordCount,
                    Flags = BufferExtendedShaderResourceViewFlags.Raw,
                },
            };
            var srv = _device.CreateShaderResourceView(buffer, srvDesc);
            created = new SyntheticBufferSrvEntry(buffer, srv);
        }
        else
        {
            var compCount = Math.Clamp(reflected.ComponentCount, 1, 4);
            var fmt = ResolveTypedBufferFormat(reflected.ReturnType, compCount, allowThreeComponent: true);
            var initBytes = GenerateTypedElementBytes(logicalName, probeFrame, reflected.ReturnType, compCount, elementCount);
            var desc = new BufferDescription(
                (uint)initBytes.Length,
                BindFlags.ShaderResource,
                ResourceUsage.Immutable);
            var buffer = CreateBufferWithData(desc, initBytes);
            var srvDesc = new ShaderResourceViewDescription
            {
                Format = fmt,
                ViewDimension = ShaderResourceViewDimension.Buffer,
                Buffer = new BufferShaderResourceView
                {
                    FirstElement = 0,
                    NumElements = (uint)elementCount,
                },
            };
            var srv = _device.CreateShaderResourceView(buffer, srvDesc);
            created = new SyntheticBufferSrvEntry(buffer, srv);
        }

        _srvCache[cacheKey] = created;
        return created;
    }

    public SyntheticUavInstance CreateUav(
        string logicalName,
        int probeFrame,
        ReflectedUavBinding reflected,
        IReadOnlyList<ReflectedBufferField>? structFieldsOverride = null,
        int bufferElements = DefaultBufferElements,
        bool preferIntegerRawSeed = false)
    {
        var effectiveFields = structFieldsOverride is { Count: > 0 } ? structFieldsOverride : reflected.StructFields;

        switch (reflected.InputType)
        {
            case ShaderInputType.UnorderedAccessViewRWStructured:
            case ShaderInputType.UnorderedAccessViewAppendStructured:
            case ShaderInputType.UnorderedAccessViewConsumeStructured:
            case ShaderInputType.UnorderedAccessViewRWStructuredWithCounter:
            {
                var stride = Math.Max(4u, reflected.Stride);
                var isIntegerStructured = preferIntegerRawSeed &&
                                          (effectiveFields is null || effectiveFields.Count == 0) &&
                                          reflected.InputType is ShaderInputType.UnorderedAccessViewRWStructured
                                              or ShaderInputType.UnorderedAccessViewRWStructuredWithCounter;
                var initBytes = isIntegerStructured
                    ? GenerateTypedElementBytes(
                        logicalName,
                        probeFrame,
                        ResourceReturnType.UInt,
                        componentCount: 1,
                        (int)((stride / 4u) * (uint)bufferElements))
                    : GenerateBufferBytes(logicalName, probeFrame, stride, bufferElements, effectiveFields);
                var uavFlags = reflected.InputType switch
                {
                    ShaderInputType.UnorderedAccessViewAppendStructured or
                    ShaderInputType.UnorderedAccessViewConsumeStructured => BufferUnorderedAccessViewFlags.Append,
                    ShaderInputType.UnorderedAccessViewRWStructuredWithCounter => BufferUnorderedAccessViewFlags.Counter,
                    _ => BufferUnorderedAccessViewFlags.None,
                };
                var initCount = reflected.InputType switch
                {
                    ShaderInputType.UnorderedAccessViewAppendStructured => 0u,
                    ShaderInputType.UnorderedAccessViewConsumeStructured => (uint)(bufferElements / 2),
                    ShaderInputType.UnorderedAccessViewRWStructuredWithCounter => 16u,
                    _ => KeepCounterSentinel,
                };

                var desc = new BufferDescription(
                    (uint)initBytes.Length,
                    BindFlags.UnorderedAccess | BindFlags.ShaderResource,
                    ResourceUsage.Default,
                    CpuAccessFlags.None,
                    ResourceOptionFlags.BufferStructured,
                    structureByteStride: stride);
                var buffer = CreateBufferWithData(desc, initBytes);
                var uavDesc = new UnorderedAccessViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = UnorderedAccessViewDimension.Buffer,
                    Buffer = new BufferUnorderedAccessView
                    {
                        FirstElement = 0,
                        NumElements = (uint)bufferElements,
                        Flags = uavFlags,
                    },
                };
                var uav = _device.CreateUnorderedAccessView(buffer, uavDesc);
                return new SyntheticUavInstance
                {
                    Resource = buffer,
                    Uav = uav,
                    SeedBytes = initBytes,
                    Reflection = reflected,
                    Stride = stride,
                    Width = bufferElements,
                    Height = 1,
                    DepthOrSlices = 1,
                    InitialCount = initCount,
                };
            }

            case ShaderInputType.UnorderedAccessViewRWByteAddress:
            {
                var dwordCount = bufferElements * 4;
                var initBytes = preferIntegerRawSeed
                    ? GenerateTypedElementBytes(logicalName, probeFrame, ResourceReturnType.UInt, componentCount: 1, dwordCount)
                    : GenerateBufferBytes(logicalName, probeFrame, stride: 16u, bufferElements, structFields: null);
                var desc = new BufferDescription(
                    (uint)initBytes.Length,
                    BindFlags.UnorderedAccess | BindFlags.ShaderResource,
                    ResourceUsage.Default,
                    CpuAccessFlags.None,
                    ResourceOptionFlags.BufferAllowRawViews,
                    structureByteStride: 0);
                var buffer = CreateBufferWithData(desc, initBytes);
                var uavDesc = new UnorderedAccessViewDescription
                {
                    Format = Format.R32_Typeless,
                    ViewDimension = UnorderedAccessViewDimension.Buffer,
                    Buffer = new BufferUnorderedAccessView
                    {
                        FirstElement = 0,
                        NumElements = (uint)dwordCount,
                        Flags = BufferUnorderedAccessViewFlags.Raw,
                    },
                };
                var uav = _device.CreateUnorderedAccessView(buffer, uavDesc);
                return new SyntheticUavInstance
                {
                    Resource = buffer,
                    Uav = uav,
                    SeedBytes = initBytes,
                    Reflection = reflected,
                    Stride = 4u,
                    Width = dwordCount,
                    Height = 1,
                    DepthOrSlices = 1,
                    InitialCount = KeepCounterSentinel,
                };
            }

            default:
                return CreateTypedUav(logicalName, probeFrame, reflected, bufferElements);
        }
    }

    public byte[] ReadBackUav(
        ID3D11DeviceContext context,
        SyntheticUavInstance uav,
        ID3D11Buffer counterStaging,
        out uint? counterValue)
    {
        counterValue = null;
        if (uav.Reflection.HasCounter)
        {
            context.CopyStructureCount(counterStaging, 0, uav.Uav);
            var mappedCounter = context.Map(counterStaging, MapMode.Read);
            try
            {
                counterValue = (uint)Marshal.ReadInt32(mappedCounter.DataPointer);
            }
            finally
            {
                context.Unmap(counterStaging, 0);
            }
        }

        switch (uav.Resource)
        {
            case ID3D11Buffer gpuBuf:
                return ReadBackBuffer(context, gpuBuf, uav.SeedBytes.Length);

            case ID3D11Texture1D gpuTex1D:
                return ReadBackTexture1D(context, gpuTex1D, uav);

            case ID3D11Texture2D gpuTex2D:
                return ReadBackTexture2D(context, gpuTex2D, uav);

            case ID3D11Texture3D gpuTex3D:
                return ReadBackTexture3D(context, gpuTex3D, uav);

            default:
                throw new NotSupportedException($"Unsupported UAV resource type: {uav.Resource.GetType().Name}");
        }
    }

    internal static byte[] GenerateBufferBytes(
        string logicalName,
        int probeFrame,
        uint stride,
        int elementCount,
        IReadOnlyList<ReflectedBufferField>? structFields)
    {
        var bytes = new byte[elementCount * (int)stride];
        var seed = ComputeFnv1a(logicalName) ^ (uint)(probeFrame * 0x9E3779B9u);

        for (var e = 0; e < elementCount; e++)
        {
            var elemBase = e * (int)stride;
            if (structFields is { Count: > 0 })
            {
                foreach (var field in structFields)
                    WriteTypedField(bytes, elemBase + field.Offset, field.Size, field.Type, seed, e);
            }
            else
            {
                // Guaranteed non-zero, finite, distinct per element & lane with well-separated adjacent pairs (e=2i, e=2i+1).
                var dwords = (int)(stride / 4);
                var sign = (e & 1) == 0 ? -1.0f : 1.0f;
                for (var d = 0; d < dwords; d++)
                {
                    var h = MixHash(seed, (uint)e, (uint)d);
                    var u = (h & 0xFFFFu) / 65535.0f;
                    var val = (d % 4) switch
                    {
                        0 => sign * (0.25f + (0.45f * u)),
                        1 => ((e & 2) == 0 ? -1.0f : 1.0f) * (0.20f + (0.45f * u)),
                        2 => 0.15f + (0.55f * u),
                        _ => 0.30f + (0.55f * u),
                    };
                    BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(elemBase + (d * 4), 4), val);
                }
            }
        }

        return bytes;
    }

    internal static byte[] GenerateTypedElementBytes(
        string logicalName,
        int probeFrame,
        ResourceReturnType returnType,
        int componentCount,
        int elementCount)
    {
        var stride = componentCount * 4;
        var bytes = new byte[elementCount * stride];
        var seed = ComputeFnv1a(logicalName) ^ (uint)(probeFrame * 0x9E3779B9u);

        for (var e = 0; e < elementCount; e++)
        {
            var elemBase = e * stride;
            for (var c = 0; c < componentCount; c++)
            {
                var h = MixHash(seed, (uint)e, (uint)c);
                var off = elemBase + (c * 4);
                switch (returnType)
                {
                    case ResourceReturnType.UInt:
                        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(off, 4), 1u + (h % 31u));
                        break;
                    case ResourceReturnType.SInt:
                        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(off, 4), (int)(h % 31u) - 15);
                        break;
                    default:
                    {
                        var u = (h & 0xFFFFu) / 65535.0f;
                        var val = 0.15f + (0.75f * u);
                        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(off, 4), val);
                        break;
                    }
                }
            }
        }

        return bytes;
    }

    internal static Format ResolveTypedBufferFormat(
        ResourceReturnType returnType,
        int componentCount,
        bool allowThreeComponent)
    {
        var effComp = !allowThreeComponent && componentCount == 3
            ? 4
            : Math.Clamp(componentCount, 1, 4);

        return (returnType, effComp) switch
        {
            (ResourceReturnType.UInt, 1) => Format.R32_UInt,
            (ResourceReturnType.UInt, 2) => Format.R32G32_UInt,
            (ResourceReturnType.UInt, 3) => Format.R32G32B32_UInt,
            (ResourceReturnType.UInt, _) => Format.R32G32B32A32_UInt,
            (ResourceReturnType.SInt, 1) => Format.R32_SInt,
            (ResourceReturnType.SInt, 2) => Format.R32G32_SInt,
            (ResourceReturnType.SInt, 3) => Format.R32G32B32_SInt,
            (ResourceReturnType.SInt, _) => Format.R32G32B32A32_SInt,
            (_, 1) => Format.R32_Float,
            (_, 2) => Format.R32G32_Float,
            (_, 3) => Format.R32G32B32_Float,
            _ => Format.R32G32B32A32_Float,
        };
    }

    private SyntheticUavInstance CreateTypedUav(
        string logicalName,
        int probeFrame,
        ReflectedUavBinding reflected,
        int bufferElements)
    {
        // Promote 3-component typed UAVs to 4-component R32G32B32A32_* because D3D11 forbids R32G32B32_* UAVs.
        var promotedComp = reflected.ComponentCount == 3 ? 4 : Math.Clamp(reflected.ComponentCount, 1, 4);
        var fmt = ResolveTypedBufferFormat(reflected.ReturnType, promotedComp, allowThreeComponent: false);
        var elemStride = (uint)(promotedComp * 4);

        switch (reflected.Dimension)
        {
            case ShaderResourceViewDimension.Buffer:
            {
                var initBytes = GenerateTypedElementBytes(logicalName, probeFrame, reflected.ReturnType, promotedComp, bufferElements);
                var desc = new BufferDescription(
                    (uint)initBytes.Length,
                    BindFlags.UnorderedAccess | BindFlags.ShaderResource);
                var buffer = CreateBufferWithData(desc, initBytes);
                var uavDesc = new UnorderedAccessViewDescription(
                    buffer,
                    fmt,
                    firstElement: 0,
                    numElements: (uint)bufferElements);
                var uav = _device.CreateUnorderedAccessView(buffer, uavDesc);
                return new SyntheticUavInstance
                {
                    Resource = buffer,
                    Uav = uav,
                    SeedBytes = initBytes,
                    Reflection = reflected,
                    Stride = elemStride,
                    Width = bufferElements,
                    Height = 1,
                    DepthOrSlices = 1,
                    InitialCount = KeepCounterSentinel,
                };
            }

            case ShaderResourceViewDimension.Texture1D:
            case ShaderResourceViewDimension.Texture1DArray:
            {
                var isArray = reflected.Dimension == ShaderResourceViewDimension.Texture1DArray;
                var slices = isArray ? DefaultTex2DArraySlices : 1;
                var width = DefaultTex1DSize;
                var totalElems = width * slices;
                var initBytes = GenerateTypedElementBytes(logicalName, probeFrame, reflected.ReturnType, promotedComp, totalElems);
                var desc = new Texture1DDescription(
                    fmt,
                    (uint)width,
                    arraySize: (uint)slices,
                    mipLevels: 1,
                    BindFlags.UnorderedAccess | BindFlags.ShaderResource);

                var handle = GCHandle.Alloc(initBytes, GCHandleType.Pinned);
                ID3D11Texture1D tex;
                try
                {
                    var basePtr = handle.AddrOfPinnedObject();
                    var sliceBytes = width * (int)elemStride;
                    var inits = new SubresourceData[slices];
                    for (var sl = 0; sl < slices; sl++)
                        inits[sl] = new SubresourceData(IntPtr.Add(basePtr, sl * sliceBytes), (uint)sliceBytes);
                    tex = _device.CreateTexture1D(desc, inits);
                }
                finally
                {
                    handle.Free();
                }

                var uavDesc = new UnorderedAccessViewDescription(
                    tex,
                    isArray,
                    fmt,
                    mipSlice: 0,
                    firstArraySlice: 0,
                    arraySize: (uint)slices);
                var uav = _device.CreateUnorderedAccessView(tex, uavDesc);
                return new SyntheticUavInstance
                {
                    Resource = tex,
                    Uav = uav,
                    SeedBytes = initBytes,
                    Reflection = reflected,
                    Stride = elemStride,
                    Width = width,
                    Height = 1,
                    DepthOrSlices = slices,
                    InitialCount = KeepCounterSentinel,
                };
            }

            case ShaderResourceViewDimension.Texture3D:
            {
                const int s = DefaultTex3DSize;
                var totalElems = s * s * s;
                var initBytes = GenerateTypedElementBytes(logicalName, probeFrame, reflected.ReturnType, promotedComp, totalElems);
                var desc = new Texture3DDescription(
                    fmt,
                    s, s, s,
                    mipLevels: 1,
                    BindFlags.UnorderedAccess | BindFlags.ShaderResource);

                var handle = GCHandle.Alloc(initBytes, GCHandleType.Pinned);
                ID3D11Texture3D tex;
                try
                {
                    var rowPitch = (uint)(s * (int)elemStride);
                    var slicePitch = rowPitch * s;
                    var init = new SubresourceData(handle.AddrOfPinnedObject(), rowPitch, slicePitch);
                    tex = _device.CreateTexture3D(desc, [init]);
                }
                finally
                {
                    handle.Free();
                }

                var uavDesc = new UnorderedAccessViewDescription(
                    tex,
                    UnorderedAccessViewDimension.Texture3D,
                    fmt,
                    mipSlice: 0,
                    firstWSlice: 0,
                    wSize: s);
                var uav = _device.CreateUnorderedAccessView(tex, uavDesc);
                return new SyntheticUavInstance
                {
                    Resource = tex,
                    Uav = uav,
                    SeedBytes = initBytes,
                    Reflection = reflected,
                    Stride = elemStride,
                    Width = s,
                    Height = s,
                    DepthOrSlices = s,
                    InitialCount = KeepCounterSentinel,
                };
            }

            default:
            {
                var isArray = reflected.Dimension == ShaderResourceViewDimension.Texture2DArray;
                var slices = isArray ? DefaultTex2DArraySlices : 1;
                const int sz = DefaultTex2DSize;
                var totalElems = sz * sz * slices;
                var initBytes = GenerateTypedElementBytes(logicalName, probeFrame, reflected.ReturnType, promotedComp, totalElems);
                var desc = new Texture2DDescription(
                    fmt,
                    sz, sz,
                    arraySize: (uint)slices,
                    mipLevels: 1,
                    BindFlags.UnorderedAccess | BindFlags.ShaderResource);

                var handle = GCHandle.Alloc(initBytes, GCHandleType.Pinned);
                ID3D11Texture2D tex;
                try
                {
                    var basePtr = handle.AddrOfPinnedObject();
                    var rowBytes = sz * (int)elemStride;
                    var sliceBytes = sz * rowBytes;
                    var inits = new SubresourceData[slices];
                    for (var sl = 0; sl < slices; sl++)
                        inits[sl] = new SubresourceData(IntPtr.Add(basePtr, sl * sliceBytes), (uint)rowBytes);
                    tex = _device.CreateTexture2D(desc, inits);
                }
                finally
                {
                    handle.Free();
                }

                var uavDesc = isArray
                    ? new UnorderedAccessViewDescription(
                        tex,
                        UnorderedAccessViewDimension.Texture2DArray,
                        fmt,
                        mipSlice: 0,
                        firstArraySlice: 0,
                        arraySize: (uint)slices)
                    : new UnorderedAccessViewDescription(
                        tex,
                        UnorderedAccessViewDimension.Texture2D,
                        fmt,
                        mipSlice: 0,
                        firstArraySlice: 0,
                        arraySize: 1);
                var uav = _device.CreateUnorderedAccessView(tex, uavDesc);
                return new SyntheticUavInstance
                {
                    Resource = tex,
                    Uav = uav,
                    SeedBytes = initBytes,
                    Reflection = reflected,
                    Stride = elemStride,
                    Width = sz,
                    Height = sz,
                    DepthOrSlices = slices,
                    InitialCount = KeepCounterSentinel,
                };
            }
        }
    }

    private ID3D11Buffer CreateBufferWithData(BufferDescription desc, byte[] initBytes)
    {
        var handle = GCHandle.Alloc(initBytes, GCHandleType.Pinned);
        try
        {
            var init = new SubresourceData(handle.AddrOfPinnedObject());
            return _device.CreateBuffer(desc, init);
        }
        finally
        {
            handle.Free();
        }
    }

    private byte[] ReadBackBuffer(ID3D11DeviceContext context, ID3D11Buffer gpuBuf, int byteWidth)
    {
        var stagingDesc = new BufferDescription(
            (uint)byteWidth,
            BindFlags.None,
            ResourceUsage.Staging,
            CpuAccessFlags.Read);
        using var staging = _device.CreateBuffer(stagingDesc);
        context.CopyResource(staging, gpuBuf);
        var mapped = context.Map(staging, MapMode.Read);
        try
        {
            var result = new byte[byteWidth];
            Marshal.Copy(mapped.DataPointer, result, 0, byteWidth);
            return result;
        }
        finally
        {
            context.Unmap(staging, 0);
        }
    }

    private byte[] ReadBackTexture1D(ID3D11DeviceContext context, ID3D11Texture1D gpuTex, SyntheticUavInstance uav)
    {
        var stagingDesc = gpuTex.Description with
        {
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None,
        };
        using var staging = _device.CreateTexture1D(stagingDesc);
        context.CopyResource(staging, gpuTex);

        var rowBytes = uav.Width * (int)uav.Stride;
        var result = new byte[rowBytes * uav.DepthOrSlices];
        for (uint sl = 0; sl < (uint)uav.DepthOrSlices; sl++)
        {
            var mapped = context.Map(staging, sl);
            try
            {
                Marshal.Copy(mapped.DataPointer, result, (int)sl * rowBytes, rowBytes);
            }
            finally
            {
                context.Unmap(staging, sl);
            }
        }

        return result;
    }

    private byte[] ReadBackTexture2D(ID3D11DeviceContext context, ID3D11Texture2D gpuTex, SyntheticUavInstance uav)
    {
        var stagingDesc = gpuTex.Description with
        {
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None,
        };
        using var staging = _device.CreateTexture2D(stagingDesc);
        context.CopyResource(staging, gpuTex);

        var rowBytes = uav.Width * (int)uav.Stride;
        var sliceBytes = rowBytes * uav.Height;
        var result = new byte[sliceBytes * uav.DepthOrSlices];
        for (uint sl = 0; sl < (uint)uav.DepthOrSlices; sl++)
        {
            var mapped = context.Map(staging, sl);
            try
            {
                var sliceBase = (int)sl * sliceBytes;
                for (var y = 0; y < uav.Height; y++)
                {
                    Marshal.Copy(
                        IntPtr.Add(mapped.DataPointer, (int)(y * mapped.RowPitch)),
                        result,
                        sliceBase + (y * rowBytes),
                        rowBytes);
                }
            }
            finally
            {
                context.Unmap(staging, sl);
            }
        }

        return result;
    }

    private byte[] ReadBackTexture3D(ID3D11DeviceContext context, ID3D11Texture3D gpuTex, SyntheticUavInstance uav)
    {
        var stagingDesc = gpuTex.Description with
        {
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None,
        };
        using var staging = _device.CreateTexture3D(stagingDesc);
        context.CopyResource(staging, gpuTex);

        var rowBytes = uav.Width * (int)uav.Stride;
        var sliceBytes = rowBytes * uav.Height;
        var result = new byte[sliceBytes * uav.DepthOrSlices];
        var mapped = context.Map(staging, 0);
        try
        {
            for (var z = 0; z < uav.DepthOrSlices; z++)
            {
                var zSrc = IntPtr.Add(mapped.DataPointer, (int)(z * mapped.DepthPitch));
                var zDst = z * sliceBytes;
                for (var y = 0; y < uav.Height; y++)
                {
                    Marshal.Copy(
                        IntPtr.Add(zSrc, (int)(y * mapped.RowPitch)),
                        result,
                        zDst + (y * rowBytes),
                        rowBytes);
                }
            }
        }
        finally
        {
            context.Unmap(staging, 0);
        }

        return result;
    }

    private static void WriteTypedField(
        byte[] bytes,
        int fieldBase,
        int fieldSize,
        ShaderVariableType varType,
        uint seed,
        int elementIndex)
    {
        if (varType == ShaderVariableType.Double)
        {
            var qwords = fieldSize / 8;
            for (var q = 0; q < qwords; q++)
            {
                var off = fieldBase + (q * 8);
                if (off < 0 || off + 8 > bytes.Length)
                    break;
                var h = MixHash(seed, (uint)elementIndex, (uint)(fieldBase + q));
                var u = (h & 0xFFFFu) / 65535.0;
                BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(off, 8), 0.2 + (0.6 * u));
            }

            return;
        }

        var dwords = fieldSize / 4;
        var sign = (elementIndex & 1) == 0 ? -1.0f : 1.0f;
        for (var d = 0; d < dwords; d++)
        {
            var off = fieldBase + (d * 4);
            if (off < 0 || off + 4 > bytes.Length)
                break;

            var h = MixHash(seed, (uint)elementIndex, (uint)(fieldBase + d));
            switch (varType)
            {
                case ShaderVariableType.Int:
                    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(off, 4), 1 + (int)(h % 15u));
                    break;
                case ShaderVariableType.UInt:
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(off, 4), h % 16u);
                    break;
                case ShaderVariableType.Bool:
                    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(off, 4), (h & 1u) == 0 ? 1 : 0);
                    break;
                default:
                {
                    var u = (h & 0xFFFFu) / 65535.0f;
                    var val = (d % 4) switch
                    {
                        0 => sign * (0.25f + (0.45f * u)),
                        1 => ((elementIndex & 2) == 0 ? -1.0f : 1.0f) * (0.20f + (0.45f * u)),
                        2 => 0.15f + (0.55f * u),
                        _ => 0.30f + (0.55f * u),
                    };
                    BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(off, 4), val);
                    break;
                }
            }
        }
    }

    private static uint ComputeFieldsSignature(IReadOnlyList<ReflectedBufferField>? fields)
    {
        if (fields is null || fields.Count == 0)
            return 0u;

        var h = 2166136261u;
        foreach (var f in fields)
        {
            h = (h ^ (uint)f.Offset) * 16777619u;
            h = (h ^ (uint)f.Size) * 16777619u;
            h = (h ^ (uint)f.Type) * 16777619u;
        }

        return h;
    }

    private static uint ComputeFnv1a(string text)
    {
        var h = 2166136261u;
        foreach (var c in text)
        {
            h ^= c;
            h *= 16777619u;
        }

        return h;
    }

    private static uint MixHash(uint seed, uint a, uint b)
    {
        var h = seed ^ (a * 0x9E3779B9u);
        h ^= h >> 16;
        h *= 0x85EBCA6Bu;
        h ^= b * 0xC2B2AE35u;
        h ^= h >> 13;
        h *= 0x27D4EB2Fu;
        return h ^ (h >> 16);
    }

    public void Dispose()
    {
        foreach (var entry in _srvCache.Values)
        {
            entry.Srv.Dispose();
            entry.Buffer.Dispose();
        }

        _srvCache.Clear();
    }
}
