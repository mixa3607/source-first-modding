using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using AssetRipper.Assets;
using AssetRipper.Assets.Collections;
using AssetRipper.Assets.Metadata;
using AssetRipper.Assets.Traversal;
using AssetRipper.Export.UnityProjects;
using AssetRipper.Primitives;
using AssetRipper.SourceGenerated.Classes.ClassID_189;
using AssetRipper.SourceGenerated.Classes.ClassID_43;
using AssetRipper.SourceGenerated.Classes.ClassID_83;
using AssetRipper.SourceGenerated.Extensions;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Guids;

/// <summary>
/// Computes a PathID-free, sharedassets-free, streaming-offset-free SHA-256 fingerprint
/// for an <see cref="ExportCollection"/> to disambiguate assets that share a primary key.
/// </summary>
internal static class AssetIdentityFingerprint
{
    public static string Compute(ExportCollection collection)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var walker = new DeterministicHashWalker(hash);

        foreach (var asset in collection.Assets)
        {
            AppendInt32(hash, asset.ClassID);
            AppendString(hash, asset.AssetBundleName ?? string.Empty);

            // Hash actual external/streamed payload bytes rather than volatile .resS offsets.
            AppendPayloadData(hash, asset);

            walker.Walk(asset);
        }

        return Convert.ToHexString(hash.GetCurrentHash());
    }

    private static void AppendPayloadData(IncrementalHash hash, IUnityObjectBase asset)
    {
        try
        {
            switch (asset)
            {
                case IImageTexture imageTexture:
                    AppendTaggedBytes(hash, "img", imageTexture.GetImageData());
                    break;
                case IAudioClip audioClip:
                    AppendTaggedBytes(hash, "aud", audioClip.GetAudioData());
                    break;
                case IMesh mesh:
                    AppendTaggedBytes(hash, "msh", mesh.GetVertexDataBytes());
                    break;
            }
        }
        catch
        {
            AppendString(hash, "payload:unavailable");
        }
    }

    private static void AppendTaggedBytes(IncrementalHash hash, string tag, ReadOnlySpan<byte> bytes)
    {
        AppendString(hash, tag);
        AppendInt32(hash, bytes.Length);
        if (bytes.Length > 0)
            hash.AppendData(bytes);
    }

    private static void AppendString(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        AppendInt32(hash, bytes.Length);
        if (bytes.Length > 0)
            hash.AppendData(bytes);
    }

    private static void AppendInt32(IncrementalHash hash, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        hash.AppendData(buf);
    }

    private static void AppendInt64(IncrementalHash hash, long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(buf, value);
        hash.AppendData(buf);
    }

    private sealed class DeterministicHashWalker(IncrementalHash hash) : AssetWalker
    {
        private readonly IncrementalHash _hash = hash;
        private AssetCollection? _currentCollection;

        public void Walk(IUnityObjectBase asset)
        {
            _currentCollection = asset.Collection;
            try
            {
                asset.WalkStandard(this);
            }
            catch
            {
                AppendString(_hash, "walk:error");
            }
            finally
            {
                _currentCollection = null;
            }
        }

        public override bool EnterField(IUnityAssetBase asset, string name)
        {
            // Skip volatile external stream offsets/paths; actual payload bytes are hashed separately.
            if (name is "m_StreamData" or "m_Resource")
                return false;

            AppendString(_hash, name);
            return true;
        }

        public override bool EnterList<T>(IReadOnlyList<T> list)
        {
            AppendInt32(_hash, list.Count);
            return true;
        }

        public override bool EnterDictionary<TKey, TValue>(IReadOnlyCollection<KeyValuePair<TKey, TValue>> dictionary)
        {
            AppendInt32(_hash, dictionary.Count);
            return true;
        }

        public override void VisitPrimitive<T>(T value)
        {
            switch (value)
            {
                case bool b:
                    _hash.AppendData([b ? (byte)1 : (byte)0]);
                    break;
                case byte b:
                    _hash.AppendData([b]);
                    break;
                case sbyte sb:
                    _hash.AppendData([(byte)sb]);
                    break;
                case short s:
                    AppendInt32(_hash, s);
                    break;
                case ushort us:
                    AppendInt32(_hash, us);
                    break;
                case int i:
                    AppendInt32(_hash, i);
                    break;
                case uint ui:
                    AppendInt64(_hash, ui);
                    break;
                case long l:
                    AppendInt64(_hash, l);
                    break;
                case ulong ul:
                    AppendInt64(_hash, unchecked((long)ul));
                    break;
                case float f:
                    AppendInt32(_hash, BitConverter.SingleToInt32Bits(f));
                    break;
                case double d:
                    AppendInt64(_hash, BitConverter.DoubleToInt64Bits(d));
                    break;
                case char c:
                    AppendInt32(_hash, c);
                    break;
                case string s:
                    AppendString(_hash, s);
                    break;
                case Utf8String u:
                    AppendTaggedBytes(_hash, "u8", u.Data);
                    break;
                case byte[] bytes:
                    AppendTaggedBytes(_hash, "bin", bytes);
                    break;
                default:
                    AppendString(_hash, value.ToString() ?? string.Empty);
                    break;
            }
        }

        public override void VisitPPtr<TAsset>(PPtr<TAsset> pptr)
        {
            if (pptr.IsNull || _currentCollection is null)
            {
                AppendString(_hash, "pptr:null");
                return;
            }

            if (_currentCollection.TryGetAsset(pptr.FileID, pptr.PathID, out var target))
            {
                AppendString(_hash, "pptr:ref");
                AppendInt32(_hash, target.ClassID);
                AppendString(_hash, target.GetBestDirectory().ToLowerInvariant());
                AppendString(_hash, target.GetBestName().ToLowerInvariant());
            }
            else
            {
                AppendString(_hash, "pptr:missing");
            }
        }
    }
}
