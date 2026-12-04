using System;
using System.Collections.Generic;
using SkiaSharp;

namespace MinorShift.Emuera.Content;

internal abstract class AbstractImage : AContentFile
{
	public const int MAX_IMAGESIZE = 8192;
	public abstract SKBitmap Bitmap { get; set; }
}

internal sealed class ConstImage(string filepath, SKImageInfo info) : AbstractImage
{
    // Used by the interpreter and renderer under the session's shared lock.
    private const long CacheBudget = 32L * 1024 * 1024;
    private static readonly LinkedList<ConstImage> Loaded = new();
    private static long loadedBytes;
    private readonly LinkedListNode<ConstImage> cacheNode = new(null);
    private SKBitmap bitmap;

    public int Width { get; } = info.Width;
    public int Height { get; } = info.Height;
    public override bool IsCreated => true;

    public override SKBitmap Bitmap
    {
        get
        {
            if (bitmap != null)
            {
                Loaded.Remove(cacheNode);
                Loaded.AddLast(cacheNode);
                return bitmap;
            }

            TrimCache((long)Width * Height * 4);
            Bitmap = ImgUtils.LoadImage(filepath);
            return bitmap;
        }
        set
        {
            if (ReferenceEquals(bitmap, value)) return;
            Dispose();
            if (value == null) return;
            TrimCache(value.ByteCount);
            bitmap = value;
            cacheNode.Value = this;
            Loaded.AddLast(cacheNode);
            loadedBytes += value.ByteCount;
        }
    }

    private static void TrimCache(long required)
    {
        while (Loaded.First is { } oldest && loadedBytes + required > CacheBudget)
            oldest.Value.Dispose();
    }

    public static void ClearCache()
    {
        while (Loaded.First is { } first)
            first.Value.Dispose();
    }

    public override void Dispose()
    {
        if (bitmap == null) return;
        Loaded.Remove(cacheNode);
        loadedBytes -= bitmap.ByteCount;
        bitmap.Dispose();
        bitmap = null;
    }
}
