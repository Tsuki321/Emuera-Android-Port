using System.Drawing;
using MinorShift.Emuera.GameView;
using MinorShift.Emuera.Platform;
using Xunit;

namespace Emuera.Tests;

public class ConsoleWrapLayoutTests
{
	private static readonly StringStyle DefaultStyle = new(Color.White, EngineFontStyle.Regular, "Arial");

	// Deterministic 10px per UTF-16 char (or 20px per surrogate pair) measurer.
	private static float MeasureFixed(string text, EngineFont _)
	{
		if (string.IsNullOrEmpty(text)) return 0f;
		int units = 0;
		for (int i = 0; i < text.Length; i++)
		{
			if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
			{
				units += 2;
				i++;
			}
			else
			{
				units += 1;
			}
		}
		return units * 10f;
	}

	private static string RowText(WrappedVisualRow row) =>
		string.Concat(row.Segments.Select(s => s.TextSlice ?? string.Empty));

	[Fact]
	public void WrapDisabled_ReturnsSingleRowPreservingOriginalPointX()
	{
		var btn = new ConsoleButtonString(null, [new ConsoleStyledString("Hello world from EraTW", DefaultStyle)])
		{
			PointX = 35
		};
		var line = new ConsoleDisplayLine([btn], true, false);

		var rows = ConsoleWrapLayout.WrapLine(line, 60f, wrapEnabled: false, MeasureFixed);

		Assert.Single(rows);
		Assert.Single(rows[0].Segments);
		Assert.Equal(35f, rows[0].Segments[0].X);
		Assert.Equal("Hello world from EraTW", RowText(rows[0]));
	}

	[Fact]
	public void LongEnglishProse_WrapsAtWordBoundariesWithoutLeadingSpaces()
	{
		var btn = new ConsoleButtonString(null, [new ConsoleStyledString("Hello brave new world today", DefaultStyle)]);
		var line = new ConsoleDisplayLine([btn], true, false);

		// Max width = 120px (12 chars): "Hello brave " (12), "new world " (10), "today" (5)
		var rows = ConsoleWrapLayout.WrapLine(line, 120f, wrapEnabled: true, MeasureFixed);

		Assert.Equal(3, rows.Count);
		Assert.Equal("Hello brave ", RowText(rows[0]));
		Assert.Equal("new world ", RowText(rows[1]));
		Assert.Equal("today", RowText(rows[2]));
		Assert.All(rows, r => Assert.True(r.TotalWidth <= 120f));
	}

	[Fact]
	public void LongCjkTextWithoutSpaces_WrapsCleanlyWithinMaxWidth()
	{
		const string cjk = "あいうえおかきくけこさしすせそ";
		var btn = new ConsoleButtonString(null, [new ConsoleStyledString(cjk, DefaultStyle)]);
		var line = new ConsoleDisplayLine([btn], true, false);

		var rows = ConsoleWrapLayout.WrapLine(line, 50f, wrapEnabled: true, MeasureFixed);

		Assert.Equal(3, rows.Count);
		Assert.Equal("あいうえお", RowText(rows[0]));
		Assert.Equal("かきくけこ", RowText(rows[1]));
		Assert.Equal("さしすせそ", RowText(rows[2]));
	}

	[Fact]
	public void WholeClickableButton_MovesToNextRowInsteadOfSplitting()
	{
		var prefix = new ConsoleButtonString(null, [new ConsoleStyledString("Choose: ", DefaultStyle)]);
		var option = new ConsoleButtonString(null, [new ConsoleStyledString("[1] Talk", DefaultStyle)], 1);
		var line = new ConsoleDisplayLine([prefix, option], true, false);

		// prefix=80px, option=80px, maxWidth=120px -> option fits on its own row without splitting
		var rows = ConsoleWrapLayout.WrapLine(line, 120f, wrapEnabled: true, MeasureFixed);

		Assert.Equal(2, rows.Count);
		Assert.Equal("Choose: ", RowText(rows[0]));
		Assert.Equal("[1] Talk", RowText(rows[1]));
		Assert.Single(rows[1].Segments);
		Assert.Same(option, rows[1].Segments[0].Button);
	}

	[Fact]
	public void OverlongSingleWordAndButton_SplitsSafelyPreservingAllCharacters()
	{
		const string word = "Supercalifragilistic";
		var btn = new ConsoleButtonString(null, [new ConsoleStyledString(word, DefaultStyle)], 7);
		var line = new ConsoleDisplayLine([btn], true, false);

		var rows = ConsoleWrapLayout.WrapLine(line, 60f, wrapEnabled: true, MeasureFixed);

		Assert.True(rows.Count >= 4);
		Assert.Equal(word, string.Concat(rows.Select(RowText)));
		Assert.All(rows, r => Assert.True(r.TotalWidth <= 60f));
	}

	[Fact]
	public void DrawlineHorizontalSeparator_TruncatesToSingleRow()
	{
		var divider = new ConsoleButtonString(null, [new ConsoleStyledString(new string('-', 80), DefaultStyle)]);
		var line = new ConsoleDisplayLine([divider], true, false);

		var rows = ConsoleWrapLayout.WrapLine(line, 100f, wrapEnabled: true, MeasureFixed);

		Assert.Single(rows);
		Assert.Equal(new string('-', 10), RowText(rows[0]));
		Assert.True(rows[0].TotalWidth <= 100f);
	}

	[Fact]
	public void CenterAndRightAlignment_AlignDynamicallyAgainstMaxWidth()
	{
		var centerBtn = new ConsoleButtonString(null, [new ConsoleStyledString("Title", DefaultStyle)]);
		var centerLine = new ConsoleDisplayLine([centerBtn], true, false);
		centerLine.SetAlignment(DisplayLineAlignment.CENTER, 1000);

		var centerRows = ConsoleWrapLayout.WrapLine(centerLine, 200f, wrapEnabled: true, MeasureFixed);
		Assert.Single(centerRows);
		// "Title" = 50px; centered in 200px => X = 75px
		Assert.Equal(75f, centerRows[0].Segments[0].X);

		var rightBtn = new ConsoleButtonString(null, [new ConsoleStyledString("End", DefaultStyle)]);
		var rightLine = new ConsoleDisplayLine([rightBtn], true, false);
		rightLine.SetAlignment(DisplayLineAlignment.RIGHT, 1000);

		var rightRows = ConsoleWrapLayout.WrapLine(rightLine, 200f, wrapEnabled: true, MeasureFixed);
		Assert.Single(rightRows);
		// "End" = 30px; right-aligned in 200px => X = 170px
		Assert.Equal(170f, rightRows[0].Segments[0].X);
	}

	[Fact]
	public void LockedPointXLine_RemainsUnwrappedWithOriginalCoordinates()
	{
		var lockedBtn = new ConsoleButtonString(null, [new ConsoleStyledString("Positioned text", DefaultStyle)])
		{
			PointX = 140,
			PointXisLocked = true
		};
		var line = new ConsoleDisplayLine([lockedBtn], true, false);

		var rows = ConsoleWrapLayout.WrapLine(line, 100f, wrapEnabled: true, MeasureFixed);

		Assert.Single(rows);
		Assert.Equal(140f, rows[0].Segments[0].X);
		Assert.Equal("Positioned text", RowText(rows[0]));
	}

	[Fact]
	public void SurrogatePairs_AreNeverSplitMidPair()
	{
		const string emojis = "😀😁😂😃😄";
		var btn = new ConsoleButtonString(null, [new ConsoleStyledString(emojis, DefaultStyle)]);
		var line = new ConsoleDisplayLine([btn], true, false);

		// Each emoji measures 20px; maxWidth = 30px fits 1 emoji per row (never half a surrogate pair)
		var rows = ConsoleWrapLayout.WrapLine(line, 30f, wrapEnabled: true, MeasureFixed);

		Assert.Equal(5, rows.Count);
		Assert.Equal(emojis, string.Concat(rows.Select(RowText)));
		foreach (var row in rows)
		{
			string s = RowText(row);
			Assert.Equal(2, s.Length);
			Assert.True(char.IsSurrogatePair(s, 0));
		}
	}

	[Fact]
	public void EmptyLine_ReturnsSingleEmptyVisualRow()
	{
		var line = new ConsoleDisplayLine([], true, false);

		var rows = ConsoleWrapLayout.WrapLine(line, 100f, wrapEnabled: true, MeasureFixed);

		Assert.Single(rows);
		Assert.Empty(rows[0].Segments);
		Assert.Equal(0f, rows[0].TotalWidth);
	}
}
