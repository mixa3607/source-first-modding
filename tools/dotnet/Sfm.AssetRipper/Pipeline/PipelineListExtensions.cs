using AssetRipper.Export.UnityProjects;
using AssetRipper.Processing;

namespace Sfm.AssetRipper.Pipeline;

internal static class PipelineListExtensions
{
    public static void InsertBefore<TAnchor>(this List<IAssetProcessor> items, IAssetProcessor item)
        where TAnchor : class, IAssetProcessor
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is TAnchor)
            {
                items.Insert(i, item);
                return;
            }
        }

        throw new InvalidOperationException($"Pipeline anchor of type '{typeof(TAnchor).Name}' was not found.");
    }

    public static void InsertAfter<TAnchor>(this List<IAssetProcessor> items, IAssetProcessor item)
        where TAnchor : class, IAssetProcessor
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is TAnchor)
            {
                items.Insert(i + 1, item);
                return;
            }
        }

        throw new InvalidOperationException($"Pipeline anchor of type '{typeof(TAnchor).Name}' was not found.");
    }

    public static void Replace<TTarget>(this List<IPostExporter> items, IPostExporter replacement)
        where TTarget : class, IPostExporter
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is TTarget)
            {
                items[i] = replacement;
                return;
            }
        }

        throw new InvalidOperationException($"Pipeline item of type '{typeof(TTarget).Name}' was not found.");
    }
}
