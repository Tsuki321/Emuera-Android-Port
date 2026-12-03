using System;
using System.IO;
using SkiaSharp;

namespace MinorShift.Emuera.Content;

static class ImgUtils
{
	public static SKImageInfo? ReadImageInfo(string filepath)
	{
		try
		{
			using var codec = SKCodec.Create(filepath);
			return codec?.Info;
		}
		catch (IOException)
		{
			return null;
		}
	}

	/// <summary>
	/// Load an image from disk using SkiaSharp (supports JPEG, PNG, BMP, WebP, GIF, etc.).
	/// Returns null if the file does not exist or cannot be decoded.
	/// </summary>
	public static SKBitmap LoadImage(string filepath)
	{
		filepath = MinorShift.Emuera.Sub.PathHelper.FindFileCaseInsensitive(filepath.Replace('\\', Path.DirectorySeparatorChar));
		if (!File.Exists(filepath))
			return null;
		try
		{
			return SKBitmap.Decode(filepath);
		}
		catch
		{
			return null;
		}
	}
}
