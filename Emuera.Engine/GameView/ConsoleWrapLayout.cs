using System;
using System.Collections.Generic;
using MinorShift.Emuera.Platform;

namespace MinorShift.Emuera.GameView;

internal readonly struct WrappedSegment
{
	public WrappedSegment(float x, float width, ConsoleButtonString button, AConsoleDisplayPart part, string textSlice)
	{
		X = x;
		Width = width;
		Button = button;
		Part = part;
		TextSlice = textSlice;
	}

	public float X { get; }
	public float Width { get; }
	public ConsoleButtonString Button { get; }
	public AConsoleDisplayPart Part { get; }
	public string TextSlice { get; }
}

internal sealed class WrappedVisualRow
{
	public WrappedVisualRow(IReadOnlyList<WrappedSegment> segments, float totalWidth)
	{
		Segments = segments;
		TotalWidth = totalWidth;
	}

	public IReadOnlyList<WrappedSegment> Segments { get; }
	public float TotalWidth { get; }
}

internal static class ConsoleWrapLayout
{
	private const string DividerCharacters = "-=_*~─━―═－＝～・·—–+#";

	public static IReadOnlyList<WrappedVisualRow> WrapLine(
		ConsoleDisplayLine line,
		float maxWidth,
		bool wrapEnabled,
		Func<string, EngineFont, float> measureText)
	{
		if (line == null || line.Buttons == null || line.Buttons.Length == 0)
			return [new WrappedVisualRow(Array.Empty<WrappedSegment>(), 0f)];

		if (!wrapEnabled || maxWidth <= 0f || HasLockedPointX(line))
			return [BuildUnwrappedRow(line, measureText)];

		// Keep horizontal DRAWLINE-style separators on a single row by truncating to fit.
		if (line.Buttons.Length == 1 &&
			!line.Buttons[0].IsButton &&
			line.Buttons[0].StrArray != null &&
			line.Buttons[0].StrArray.Length == 1 &&
			line.Buttons[0].StrArray[0] is ConsoleStyledString divCss &&
			!divCss.Error &&
			!string.IsNullOrEmpty(divCss.Str) &&
			IsHorizontalDivider(divCss.Str))
		{
			float fullWidth = MeasureTextSafe(divCss.Str, divCss.Font, measureText);
			if (fullWidth > maxWidth)
			{
				int fitLen = FindMaxFitLength(divCss.Str, 0, maxWidth, divCss.Font, measureText);
				fitLen = Math.Max(fitLen, FirstScalarLength(divCss.Str, 0));
				string slice = divCss.Str.Substring(0, fitLen);
				float sliceWidth = MeasureTextSafe(slice, divCss.Font, measureText);
				return [new WrappedVisualRow([new WrappedSegment(0f, sliceWidth, line.Buttons[0], divCss, slice)], sliceWidth)];
			}
		}

		// Fast path: if the entire line fits sequentially within maxWidth, align dynamically against maxWidth.
		float totalWidth = 0f;
		foreach (var button in line.Buttons)
		{
			if (button?.StrArray == null) continue;
			totalWidth += MeasureButtonWidth(button, measureText);
		}

		if (totalWidth <= maxWidth)
		{
			float startX = line.Align switch
			{
				DisplayLineAlignment.CENTER => Math.Max(0f, (maxWidth - totalWidth) / 2f),
				DisplayLineAlignment.RIGHT => Math.Max(0f, maxWidth - totalWidth),
				_ => 0f
			};

			var segments = new List<WrappedSegment>();
			float x = startX;
			foreach (var button in line.Buttons)
			{
				if (button?.StrArray == null) continue;
				foreach (var part in button.StrArray)
				{
					if (part == null) continue;
					if (part is ConsoleStyledString css)
					{
						if (string.IsNullOrEmpty(css.Str) || css.Error) continue;
						float w = MeasureTextSafe(css.Str, css.Font, measureText);
						segments.Add(new WrappedSegment(x, w, button, css, css.Str));
						x += w;
					}
					else
					{
						float pw = Math.Max(0f, part.Width);
						segments.Add(new WrappedSegment(x, pw, button, part, null));
						x += pw;
					}
				}
			}

			return [new WrappedVisualRow(segments, x)];
		}

		// Multi-row wrapping path.
		var rows = new List<WrappedVisualRow>();
		var currentSegments = new List<WrappedSegment>();
		float curX = 0f;

		void FlushRow()
		{
			rows.Add(new WrappedVisualRow(currentSegments.ToArray(), curX));
			currentSegments.Clear();
			curX = 0f;
		}

		foreach (var button in line.Buttons)
		{
			if (button?.StrArray == null) continue;

			float buttonWidth = MeasureButtonWidth(button, measureText);
			if (button.IsButton && curX > 0f && buttonWidth <= maxWidth && curX + buttonWidth > maxWidth)
				FlushRow();

			foreach (var part in button.StrArray)
			{
				if (part == null) continue;

				if (part is ConsoleStyledString css)
				{
					if (string.IsNullOrEmpty(css.Str) || css.Error) continue;
					string str = css.Str;
					int offset = 0;

					while (offset < str.Length)
					{
						string rem = offset == 0 ? str : str.Substring(offset);
						float remWidth = MeasureTextSafe(rem, css.Font, measureText);
						if (curX + remWidth <= maxWidth)
						{
							currentSegments.Add(new WrappedSegment(curX, remWidth, button, css, rem));
							curX += remWidth;
							break;
						}

						float available = maxWidth - curX;
						int fitLen = available > 0f
							? FindMaxFitLength(str, offset, available, css.Font, measureText)
							: 0;

						if (fitLen == 0)
						{
							if (curX > 0f)
							{
								FlushRow();
								continue;
							}

							int forceLen = FirstScalarLength(str, offset);
							string forced = str.Substring(offset, forceLen);
							float forcedW = MeasureTextSafe(forced, css.Font, measureText);
							currentSegments.Add(new WrappedSegment(curX, forcedW, button, css, forced));
							curX += forcedW;
							offset += forceLen;
							if (offset < str.Length)
								FlushRow();
							continue;
						}

						int remaining = str.Length - offset;
						if (fitLen >= remaining)
						{
							currentSegments.Add(new WrappedSegment(curX, remWidth, button, css, rem));
							curX += remWidth;
							break;
						}

						int breakLimit = offset + fitLen;
						int takeLen = fitLen;

						if (!char.IsWhiteSpace(str[breakLimit]) && IsWordChar(str[breakLimit - 1]))
						{
							int breakPos = -1;
							for (int k = breakLimit - 1; k >= offset; k--)
							{
								if (IsBreakOpportunity(str[k]))
								{
									breakPos = k;
									break;
								}
							}

							if (breakPos >= offset)
							{
								takeLen = (breakPos - offset) + 1;
							}
							else if (curX > 0f)
							{
								FlushRow();
								continue;
							}
						}

						string slice = str.Substring(offset, takeLen);
						float sliceW = MeasureTextSafe(slice, css.Font, measureText);
						currentSegments.Add(new WrappedSegment(curX, sliceW, button, css, slice));
						curX += sliceW;
						offset += takeLen;

						if (offset < str.Length)
						{
							FlushRow();
							if (!button.IsButton && HasNonSpaceFrom(str, offset))
							{
								while (offset < str.Length && str[offset] == ' ')
									offset++;
							}
						}
					}
				}
				else
				{
					float pw = Math.Max(0f, part.Width);
					if (curX > 0f && curX + pw > maxWidth)
						FlushRow();

					currentSegments.Add(new WrappedSegment(curX, pw, button, part, null));
					curX += pw;
				}
			}
		}

		if (currentSegments.Count > 0 || rows.Count == 0)
			FlushRow();

		return rows;
	}

	private static WrappedVisualRow BuildUnwrappedRow(ConsoleDisplayLine line, Func<string, EngineFont, float> measureText)
	{
		var segments = new List<WrappedSegment>();
		float x = 0f;
		float maxRight = 0f;

		foreach (var button in line.Buttons)
		{
			if (button?.StrArray == null) continue;
			float bx = button.PointX >= 0 ? button.PointX : x;

			foreach (var part in button.StrArray)
			{
				if (part == null) continue;
				if (part is ConsoleStyledString css)
				{
					if (string.IsNullOrEmpty(css.Str) || css.Error)
					{
						bx += Math.Max(0f, css.Width);
						continue;
					}
					float w = MeasureTextSafe(css.Str, css.Font, measureText);
					if (w <= 0f && css.Width > 0) w = css.Width;
					segments.Add(new WrappedSegment(bx, w, button, css, css.Str));
					bx += w;
				}
				else
				{
					float pw = Math.Max(0f, part.Width);
					segments.Add(new WrappedSegment(bx, pw, button, part, null));
					bx += pw;
				}
				if (bx > maxRight) maxRight = bx;
			}

			x = bx;
		}

		return new WrappedVisualRow(segments, maxRight);
	}

	private static bool HasLockedPointX(ConsoleDisplayLine line)
	{
		foreach (var button in line.Buttons)
		{
			if (button != null && button.PointXisLocked)
				return true;
		}
		return false;
	}

	private static float MeasureButtonWidth(ConsoleButtonString button, Func<string, EngineFont, float> measureText)
	{
		float width = 0f;
		foreach (var part in button.StrArray)
		{
			if (part == null) continue;
			if (part is ConsoleStyledString css)
			{
				if (!string.IsNullOrEmpty(css.Str) && !css.Error)
					width += MeasureTextSafe(css.Str, css.Font, measureText);
			}
			else
			{
				width += Math.Max(0f, part.Width);
			}
		}
		return width;
	}

	private static float MeasureTextSafe(string text, EngineFont font, Func<string, EngineFont, float> measureText)
	{
		if (string.IsNullOrEmpty(text) || measureText == null) return 0f;
		return Math.Max(0f, measureText(text, font));
	}

	private static int FindMaxFitLength(string str, int offset, float maxWidth, EngineFont font, Func<string, EngineFont, float> measureText)
	{
		int remaining = str.Length - offset;
		if (remaining <= 0 || maxWidth <= 0f) return 0;

		int low = 0;
		int high = remaining;
		while (low < high)
		{
			int mid = low + ((high - low + 1) / 2);
			// Avoid splitting a UTF-16 surrogate pair in half.
			if (mid < remaining && char.IsHighSurrogate(str[offset + mid - 1]) && char.IsLowSurrogate(str[offset + mid]))
			{
				if (mid + 1 <= high) mid++;
				else mid--;
			}
			if (mid <= low)
				break;

			string candidate = str.Substring(offset, mid);
			float w = MeasureTextSafe(candidate, font, measureText);
			if (w <= maxWidth)
				low = mid;
			else
				high = mid - 1;
		}

		if (low > 0 && low < remaining && char.IsHighSurrogate(str[offset + low - 1]) && char.IsLowSurrogate(str[offset + low]))
			low--;

		return low;
	}

	private static int FirstScalarLength(string str, int offset)
	{
		if (offset >= str.Length) return 0;
		return char.IsHighSurrogate(str[offset]) && offset + 1 < str.Length && char.IsLowSurrogate(str[offset + 1]) ? 2 : 1;
	}

	private static bool IsHorizontalDivider(string s)
	{
		char? first = null;
		int count = 0;
		foreach (char c in s)
		{
			if (char.IsWhiteSpace(c)) continue;
			if (!DividerCharacters.Contains(c)) return false;
			first ??= c;
			if (c != first.Value) return false;
			count++;
		}
		return count >= 10;
	}

	private static bool IsWordChar(char c) =>
		(c >= 'A' && c <= 'Z') ||
		(c >= 'a' && c <= 'z') ||
		(c >= '0' && c <= '9') ||
		c == '\'' || c == '_';

	private static bool IsBreakOpportunity(char c) =>
		c == ' ' || c == '　' || c == '-' || c == '/' || c == ',' || c == '.' ||
		c == '、' || c == '。' || c == '，' || c == '．' || c == '」' || c == '』' ||
		c == '）' || c == ']';

	private static bool HasNonSpaceFrom(string str, int offset)
	{
		for (int i = offset; i < str.Length; i++)
		{
			if (str[i] != ' ')
				return true;
		}
		return false;
	}
}
