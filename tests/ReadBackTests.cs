using Xunit;

namespace CsiMcp.Tests;

public class ReadBackTests
{
    // Shaped like "Material Properties - Basic Mechanical Properties"; the values are from ETABS 23.3.2.
    private static readonly TableField[] Materials = [
        new("Material", "Material", null, true), new("UnitWeight", "Unit Weight", "kip/in3", true), new("UnitMass", "Unit Mass", "kip-s2/in4", true),
        new("E1", "E1", "kip/in2", true), new("G12", "G12", "kip/in2", true), new("U12", "U12", "", true)];
    private static readonly string[] Concrete = ["4000Psi", "8.680555555555556E-05", "2.248332521000001E-07", "3604.9965", "1502.0818750000003", "0.2"];

    private static readonly TableField[] Patterns = [
        new("Name", "Name", null, true), new("Type", "Type", null, true), new("SelfWtMult", "Self Weight", null, true), new("GUID", "GUID", null, true)];
    private static readonly string[] Dead = ["Dead", "Dead", "1", "g-dead"], Live = ["Live", "Live", "0", "g-live"], NewLive = ["IT", "Live", "0", ""];

    private static readonly TableField[] Curve = [new("Name", "Name", null, true), new("X", "X", "in", true), new("Y", "Y", "kip", true)];
    private static readonly TableField[] Springs = [new("Name", "Name", null, true), new("K", "Stiffness", "kip/in", true), new("Note", "Note", null, true)];

    private static TableData Table(TableField[] fields, params string[][] rows) =>
        new(fields.Select(f => f.FieldKey).ToArray(), rows.Length, rows.SelectMany(row => row).ToArray());

    private static ReadBack.Result Compare(TableField[] fields, string[][] before, string[][] sent, string[][] back, string key = "Any", int[]? refused = null) =>
        ReadBack.Compare(key, Table(fields, before), Table(fields, sent), Table(fields, back), fields, refused?.ToHashSet());

    private static string[] With(string[] row, int column, string value) { row = [.. row]; row[column] = value; return row; }

    [Theory]
    [InlineData("2.5", "2500", "1000 times")]
    [InlineData("2500", "2.5", "0.001 times")]
    [InlineData("2.5", "30", "12 times")]
    [InlineData("2.5", "63.5", "25.4 times")]
    [InlineData("2.5", "2.51", null)]
    [InlineData("2.5", "3", null)]
    [InlineData("2.5", "", null)]
    [InlineData("0.0000001", "0", null)]
    [InlineData("2.5", "-2.5", null)]
    public void AValueNobodyEditedThatComesBackDifferentIsAMismatch(string sent, string back, string? factor)
    {
        // An old ETABS release converted units one way only, also in cells the edit did not touch.
        string[] spring = ["S1", sent, ""], other = ["S2", "7", ""];
        var check = Compare(Springs, [spring, other], [spring, With(other, 1, "8")], [With(spring, 1, back), With(other, 1, "8")]);
        Assert.False(check.SubmittedRowsPresent);
        var cell = Assert.Single(check.Mismatches);
        Assert.Equal(("S1", "K", "kip/in", sent, back), (cell.Row, cell.Field, cell.Units, cell.Submitted, cell.ReadBack));
        Assert.StartsWith(ReadBack.Untouched, cell.Note);
        if (factor is null) Assert.DoesNotContain("unit conversion", cell.Note);
        else Assert.Contains(factor, cell.Note);
    }

    [Fact]
    public void AnEditCsiIgnoredIsNotAppliedAndNothingToApprove()
    {
        // SAP2000 27.1 keeps its own expected concrete strength and reports no error. The model is as it was.
        TableField[] fields = [new("Material", "Material", null, true), new("eFc", "eFc", "Kip/in2", true)];
        var check = Compare(fields, [["C", "4.35"]], [["C", "5.5"]], [["C", "4.35"]]);
        var cell = Assert.Single(check.NotApplied);
        Assert.Equal(("C", "eFc", "5.5", "4.35", ReadBack.NotTaken + ReadBack.OldStays), (cell.Row, cell.Field, cell.Submitted, cell.ReadBack, cell.Note));
        Assert.Empty(check.Mismatches);
        Assert.True(check.SubmittedRowsPresent);
        // The table is still not as submitted.
        Assert.False(check.Verified);
        // An emptied cell that kept its value was not taken either, and neither was an edit that stays at its old value written another way.
        Assert.Equal(ReadBack.NotTaken + ReadBack.OldStays, Assert.Single(Compare(fields, [["C", "4.35"]], [["C", ""]], [["C", "4.35"]]).NotApplied).Note);
        Assert.Single(Compare(fields, [["C", "4.35"]], [["C", "5.5"]], [["C", "4.350000000000001"]]).NotApplied);
        // The old value is no unit error, even if it is twelve times the edit.
        Assert.Equal(ReadBack.NotTaken + ReadBack.OldStays, Assert.Single(Compare(fields, [["C", "12"]], [["C", "1"]], [["C", "12"]]).NotApplied).Note);
    }

    [Fact]
    public void AnEditCsiReplacedWithItsOwnValueIsAMismatch()
    {
        TableField[] fields = [new("Material", "Material", null, true), new("eFc", "eFc", "Kip/in2", true)];
        foreach (var (back, note) in new[] { ("4.9", ReadBack.NotTaken + ReadBack.OtherStored), ("", ReadBack.NotTaken + ReadBack.NothingStored) })
        {
            var check = Compare(fields, [["C", "4.35"]], [["C", "5.5"]], [["C", back]]);
            Assert.Equal(note, Assert.Single(check.Mismatches).Note);
            Assert.Empty(check.NotApplied);
        }
        Assert.Contains("1000 times", Assert.Single(Compare(fields, [["C", "4.35"]], [["C", "5.5"]], [["C", "5500"]]).Mismatches).Note);
        // A row the edit added has no old value to keep.
        Assert.Equal(ReadBack.NotTaken + ReadBack.OtherStored, Assert.Single(Compare(fields, [["C", "4.35"]], [["C", "4.35"], ["D", "5.5"]], [["C", "4.35"], ["D", "4"]]).Mismatches).Note);
        // A value nobody edited that changed is never "not applied".
        Assert.StartsWith(ReadBack.Untouched, Assert.Single(Compare(fields, [["C", "4.35"]], [["C", "4.35"]], [["C", "4.9"]]).Mismatches).Note);
    }

    [Fact]
    public void ACorrectionCsiIgnoredLeavesTheFirstDifferenceOpen()
    {
        TableField[] fields = [new("Material", "Material", null, true), new("eFc", "eFc", "Kip/in2", true), new("Note", "Note", null, true)];
        // First import: 5.5 submitted, CSI stored 4.9. The correction submits 6, which CSI ignores, and a note it ignores too.
        var first = Compare(fields, [["C", "4.35", "a"]], [["C", "5.5", "a"]], [["C", "4.9", "a"]]);
        var correction = Compare(fields, [["C", "4.9", "a"]], [["C", "6", "b"]], [["C", "4.9", "a"]]);
        Assert.Equal(2, correction.NotApplied.Length);
        var both = correction.With(Compare(fields, [["C", "4.35", "a"]], [["C", "5.5", "a"]], [["C", "4.9", "a"]]), first);
        Assert.Equal(("eFc", "5.5", "4.9"), Assert.Single(both.Mismatches) is var open ? (open.Field, open.Submitted, open.ReadBack) : default);
        // Listed once: as still open, not also as an edit that was not applied.
        Assert.Equal("Note", Assert.Single(both.NotApplied).Field);
    }

    [Theory]
    [InlineData("12", "12.000000000000002")]
    [InlineData("0.0000868", "8.68E-05")]
    [InlineData("2.00", "2")]
    public void TheSameNumberWrittenDifferentlyIsNoDifference(string sent, string back)
    {
        var check = Compare(Springs, [["S1", "1", ""]], [["S1", sent, ""]], [["S1", back, ""]]);
        Assert.True(check.Verified);
        Assert.Empty(check.Rounded.Concat(check.Known));
    }

    [Theory]
    [InlineData("2.402769605589257", "2.40277", true)]
    [InlineData("2.40277", "2.402769605589257", true)]
    [InlineData("1.2345675", "1.234568", true)]
    [InlineData("0.35", "0.3500000001", true)]
    [InlineData("0.35", "0.354", false)]
    [InlineData("0.354", "0.35", false)]
    [InlineData("3", "3.4", false)]
    [InlineData("12.3456", "12", false)]
    [InlineData("29000", "29000.4", false)]
    [InlineData("8.004772271876737", "8.004772108946", true)]
    [InlineData("9.999997", "10.0000", true)]
    [InlineData("1234567.8", "1234570", true)]
    [InlineData("1234567.8", "1234580", false)]
    [InlineData("2.40277", "2.40278", false)]
    [InlineData("2.402769605589257", "2.40278", false)]
    [InlineData("0.000001", "0", false)]
    public void NumbersThatAgreeToSixDigitsPass(string sent, string back, bool rounding)
    {
        var check = Compare(Springs, [["S1", sent, ""]], [["S1", sent, ""]], [["S1", back, ""]]);
        Assert.Equal(rounding, check.Rounded.Length == 1 && check.Verified);
        Assert.Equal(!rounding, check.Mismatches.Length == 1);
        Assert.Empty(check.Known);
    }

    [Fact]
    public void CapitalizationIsNoChangeOfMeaning()
    {
        string[] snow = ["snow", "snow", "0", ""];
        var check = Compare(Patterns, [Dead], [Dead, snow], [["Snow", "Snow", "0", "g-new"], Dead]);
        Assert.True(check.Verified);
        Assert.Equal([ReadBack.Capitals, ReadBack.Capitals], check.Rounded.Where(c => c.Field != "GUID").Select(c => c.Note));
        // Another word is still another value, and a row in other letters does not hide a changed number.
        Assert.Single(Compare(Patterns, [Dead], [Dead, snow], [Dead, ["Snow", "Rain", "0", "g-new"]]).Mismatches);
        Assert.Contains("1000 times", Compare(Springs, [], [["s1", "2.5", ""]], [["S1", "2500", ""]]).Mismatches.Single().Note);
    }

    [Fact]
    public void LabelsThatLookLikeNumbersMustMatchExactly()
    {
        TableField[] fields = [new("Name", "Name", null, true), new("Story", "Story", null, true), new("SF", "SF", null, true), new("GUID", "GUID", null, true)];
        string[] row = ["001", "1.10", "1.20", "g"];
        Assert.True(Compare(fields, [row], [row], [With(row, 2, "1.2")]).Verified);
        Assert.False(Compare(fields, [row], [row], [With(row, 0, "1")]).SubmittedRowsPresent);
        Assert.False(Compare(fields, [row], [row], [With(row, 1, "1.1")]).SubmittedRowsPresent);
        Assert.False(Compare(fields, [With(row, 2, "1")], [With(row, 2, "1")], [With(row, 2, "1000")]).SubmittedRowsPresent);
    }

    [Fact]
    public void AMassThatChangesInItsEighthDigitCountsAsRounding()
    {
        var check = Compare(Materials, [Concrete], [Concrete], [With(Concrete, 2, "2.2483325767166326E-07")]);
        Assert.True(check.Verified);
        Assert.Empty(check.Known);
        Assert.Equal(("UnitMass", ReadBack.Rounding), (check.Rounded.Single().Field, check.Rounded.Single().Note));
        // Also where the edit set the mass itself, as for a new material.
        Assert.Single(Compare(Materials, [], [With(Concrete, 2, "2.5492905324448207")], [With(Concrete, 2, "2.5492904805560506")]).Rounded);
        Assert.False(Compare(Materials, [Concrete], [Concrete], [With(Concrete, 2, "2.24834E-07")]).SubmittedRowsPresent);
    }

    [Fact]
    public void ValuesCsiRecalculatesAreCheckedByCalculation()
    {
        var stiffer = With(Concrete, 3, "5000");
        var check = Compare(Materials, [Concrete], [stiffer], [With(stiffer, 4, "2083.3333333333335")]);
        Assert.True(check.Verified);
        Assert.Equal(ReadBack.Recalculated, check.Known.Single().Note);
        Assert.False(Compare(Materials, [Concrete], [stiffer], [With(stiffer, 4, "2083333.3333333335")]).SubmittedRowsPresent);
        var heavier = With(Concrete, 1, "0.0001");
        Assert.True(Compare(Materials, [Concrete], [heavier], [With(heavier, 2, "2.5900791282449487E-07")]).Verified);
        Assert.False(Compare(Materials, [Concrete], [heavier], [With(heavier, 2, "2.5900791282449487E-04")]).SubmittedRowsPresent);
        // Without an edit in the row there is nothing to recalculate, and an edited value has to arrive.
        Assert.False(Compare(Materials, [With(Concrete, 4, "1400")], [With(Concrete, 4, "1400")], [Concrete]).SubmittedRowsPresent);
        Assert.False(Compare(Materials, [Concrete], [With(stiffer, 4, "1400")], [With(stiffer, 4, "2083.3333333333335")]).SubmittedRowsPresent);
    }

    [Fact]
    public void AddedRowsMatchTheRowCsiCreatedInAnyOrderWithTheirEmptyCellsFilledIn()
    {
        var check = Compare(Patterns, [Dead], [Dead, NewLive], [With(NewLive, 3, "g-new"), Dead]);
        Assert.True(check.Verified);
        // The GUID CSI gave the new row is its internal ID: logged and not reported.
        Assert.Empty(check.Known);
        Assert.Equal(("GUID", ReadBack.InternalId), (check.Rounded.Single().Field, check.Rounded.Single().Note));
        Assert.False(Compare(Patterns, [Dead], [Dead, NewLive], [Dead, ["IT", "Dead", "0", "g-new"]]).SubmittedRowsPresent);
        // An existing row cannot stand in for the added one.
        Assert.Equal(["IT"], Compare(Patterns, [Dead], [Dead, NewLive], [Dead, With(Dead, 3, "g-copy")]).MissingRows);
        // A value that appears in a row nobody edited was not asked for.
        Assert.False(Compare(Springs, [["S1", "", ""]], [["S1", "", ""]], [["S1", "3", ""]]).SubmittedRowsPresent);
    }

    [Fact]
    public void LoadsOnOneFrameArePairedByTheirContent()
    {
        // UniqueName repeats and GUID is still empty, so neither identifies the added rows.
        TableField[] fields = [new("UniqueName", "UniqueName", null, true), new("LoadPattern", "LoadPattern", null, true),
            new("ForceA", "ForceA", "kip/in", true), new("GUID", "GUID", null, true)];
        string[][] sent = [["20", "Live", "0.1", ""], ["20", "Dead", "0.2", ""], ["19", "Live", "0.1", ""]];
        string[][] back = [["19", "Live", "0.10000000000000002", "a"], ["20", "Dead", "0.2", "b"], ["20", "Live", "0.10000000000000002", "c"]];
        Assert.True(Compare(fields, [], sent, back).Verified);
        back[2][2] = "100";
        var cell = Assert.Single(Compare(fields, [], sent, back).Mismatches);
        Assert.Contains("1000 times", cell.Note);
    }

    [Fact]
    public void ANewColorOrInternalIdIsAcceptedOnlyIfTheEditDidNotSetIt()
    {
        // ETABS 23 gave 117 sections of a template a new color and GUID on an unedited import.
        TableField[] fields = [new("Name", "Name", null, true), new("t3", "Depth", "in", true), new("Color", "Color", null, true), new("GUID", "GUID", null, true)];
        string[] section = ["W10X100", "11.1", "Magenta", "g-1"], back = ["W10X100", "11.1", "Blue", "g-2"];
        var check = Compare(fields, [section], [section], [back]);
        Assert.True(check.Verified);
        Assert.Equal(("Color", ReadBack.NewLabel), (check.Known.Single().Field, check.Known.Single().Note));
        Assert.Equal("GUID", check.Rounded.Single().Field);
        Assert.False(Compare(fields, [section], [With(section, 2, "Red")], [back]).SubmittedRowsPresent);
        Assert.False(Compare(fields, [section], [section], [With(back, 1, "11100")]).SubmittedRowsPresent);
    }

    [Fact]
    public void RowOrderCountsWhereItCanCarryMeaning()
    {
        string[] first = ["F1", "0", "0"], second = ["F1", "1", "5"], other = ["A1", "0", "3"];
        var check = Compare(Curve, [first, second], [first, second, other], [other, second, first]);
        Assert.Equal(["F1"], check.ReorderedRecords);
        Assert.False(check.SubmittedRowsPresent);
        Assert.Equal("The rows of 'F1' came back in another order", ReadBack.OrderText(check.ReorderedRecords));

        // Layers of a wall lie on each other in the order of their rows.
        TableField[] layers = [new("Name", "Name", null, true), new("LayerName", "Layer", null, true), new("Thickness", "Thickness", "in", true)];
        Assert.False(Compare(layers, [], [["W", "Outer", "1"], ["W", "Core", "8"]], [["W", "Core", "8"], ["W", "Outer", "1"]]).SubmittedRowsPresent);
        // Rows without a name belong to the one above, which the order of the whole table decides.
        Assert.Equal([""], Compare(Curve, [], [["B", "0", "1"], ["", "1", "2"], ["A", "0", "3"]], [["A", "0", "3"], ["B", "0", "1"], ["", "1", "2"]]).ReorderedRecords);
        // Each story has its own GUID, but the order sets the elevations.
        TableField[] stories = [new("Tower", "Tower", null, true), new("Story", "Story", null, true), new("Height", "Height", "in", true), new("GUID", "GUID", null, true)];
        string[] roof = ["T1", "Roof", "120", "g-r"], low = ["T1", "L1", "180", "g-1"];
        Assert.False(Compare(stories, [roof, low], [roof, low], [low, roof], "Story Definitions").SubmittedRowsPresent);
        Assert.True(Compare(stories, [roof, low], [roof, low], [roof, low], "Story Definitions").Verified);

        TableField[] members = [new("GroupName", "Group", null, true), new("ObjectType", "Type", null, true), new("ObjectLabel", "Label", null, true)];
        Assert.True(Compare(members, [], [["G2", "Frame", "2"], ["G1", "Frame", "1"]], [["G1", "Frame", "1"], ["G2", "Frame", "2"]], "Groups 2 - Assignments").Verified);
        Assert.Equal(["G2"], Compare(members, [], [["G2", "Frame", "2"], ["G1", "Frame", "1"]], [["G1", "Frame", "1"]], "Groups 2 - Assignments").MissingRows);
    }

    [Fact]
    public void AListSortedByNameIsNoDifference()
    {
        // ETABS 23.3.2 returned 61 load combinations, and SAP2000 27.1.0 its materials, sorted by name.
        TableField[] combos = [new("Name", "Name", null, true), new("LoadName", "Load", null, true), new("SF", "SF", "", true), new("GUID", "GUID", null, true)];
        string[][] sent = [["U2", "Dead", "1.2", ""], ["U2", "Live", "1.6", ""], ["ENV", "U2", "1", ""], ["ENV", "U1", "1", ""], ["U1", "Dead", "1.4", ""]];
        string[][] back = [["ENV", "U2", "1", "g1"], ["ENV", "U1", "1", ""], ["U1", "Dead", "1.4", "g2"], ["U2", "Dead", "1.2", "g3"], ["U2", "Live", "1.6", ""]];
        var check = Compare(combos, [], sent, back);
        Assert.True(check.Verified);
        Assert.True(check.ListedInOtherOrder);
        // It hides neither a changed factor nor a unit error.
        Assert.Equal("U2 (row 2)", Assert.Single(Compare(combos, [], sent, [.. back[..4], ["U2", "Live", "0.5", ""]]).Mismatches).Row);
        Assert.Contains("1000 times", Assert.Single(Compare(Springs, [], [["S2", "2.5", ""], ["S1", "7", ""]], [["S1", "7", ""], ["S2", "2500", ""]]).Mismatches).Note);
    }

    // Shaped like "Functions - Response Spectrum - User Defined" in ETABS 23.3.2, where only the first row shows damping and GUID.
    private static readonly TableField[] Spectrum = [new("Name", "Name", null, true), new("Period", "Period", "sec", true), new("Value", "Value", "", true),
        new("DampRatio", "Damping", "", true), new("GUID", "GUID", null, true)];
    private static readonly string[][] Uniform = [["UnifRS", "0", "1", "0.05", "g-u"], ["UnifRS", "1", "1", "", ""]];

    private static ReadBack.Result AddSpectrum(string[] damping, string[] stored, string[][]? existing = null)
    {
        string[][] Rows(string[] column, string guid) => column.Select((d, i) => new[] { "EC8", $"{i}", $"{i + 1}.5", d, i == 0 ? guid : "" }).ToArray();
        existing ??= Uniform;
        return Compare(Spectrum, existing, [.. existing, .. Rows(damping, "")], [.. Rows(stored, "g-new"), .. existing]);
    }

    [Fact]
    public void AValueStoredOncePerRecordIsNotLost()
    {
        var check = AddSpectrum(["0.05", "0.05", "0.05"], ["0.05", "", ""]);
        Assert.True(check.Verified);
        var cells = check.Known.Where(c => c.Field == "DampRatio").ToArray();
        Assert.Equal([("EC8 (row 4)", ReadBack.StoredOnce), ("EC8 (row 5)", ReadBack.StoredOnce)], cells.Select(c => (c.Row, c.Note)));

        // Lost on the first row too, another value there, or values that differ from row to row.
        Assert.Equal(3, AddSpectrum(["0.05", "0.05", "0.05"], ["", "", ""]).Mismatches.Length);
        Assert.Equal(3, AddSpectrum(["0.05", "0.05", "0.05"], ["0.02", "", ""]).Mismatches.Length);
        Assert.Equal(2, AddSpectrum(["0.05", "0.05", "0.03"], ["0.05", "", ""]).Mismatches.Length);
        // Where the table holds a value on a later row, each row has its own, so a missing one is a loss.
        Assert.Equal(2, AddSpectrum(["0.05", "0.05", "0.05"], ["0.05", "", ""], [Uniform[0], With(Uniform[1], 3, "0.02")]).Mismatches.Length);
    }

    [Fact]
    public void ANewRowThatReplacesATablesOnlyRowIsNotAnEditOfThatRow()
    {
        // ETABS 23.3.2 "Pier Label Definitions": the only row was replaced by a new one with the GUID left empty, and ETABS gave it one.
        TableField[] fields = [new("Name", "Name", null, true), new("Color", "Color", null, true), new("GUID", "GUID", null, true)];
        var check = Compare(fields, [["P1", "Yellow", "g-old"]], [["CORE", "Blue", ""]], [["CORE", "Blue", "g-new"]]);
        Assert.Empty(check.Mismatches);
        Assert.Empty(check.NotApplied);
        Assert.Empty(check.MissingRows);
        Assert.Empty(check.Known);
        Assert.True(check.Verified);
        // An empty cell of the new row that CSI fills is filled in, whatever the old row had there.
        Assert.Equal(("Color", ReadBack.FilledIn), Assert.Single(Compare(fields, [["P1", "Yellow", "g-old"]], [["CORE", "", ""]], [["CORE", "Green", "g-new"]]).Known) is var filled ? (filled.Field, filled.Note) : default);
        // A value CSI stores differently in that new row has no old value to compare with.
        Assert.Equal(ReadBack.NotTaken + ReadBack.OtherStored,
            Assert.Single(Compare(fields, [["P1", "Yellow", "g-old"]], [["CORE", "Blue", ""]], [["CORE", "Yellow", "g-new"]]).Mismatches).Note);
        // With the exported GUID it is the old row, renamed. CSI refused the name: the old one stays.
        var renamed = Compare(fields, [["P1", "Yellow", "g-old"]], [["CORE", "Yellow", "g-old"]], [["P1", "Yellow", "g-old"]]);
        Assert.Empty(renamed.MissingRows);
        Assert.Equal(("Name", "CORE", "P1"), Assert.Single(renamed.NotApplied) is var name ? (name.Field, name.Submitted, name.ReadBack) : default);
    }

    [Theory]
    [InlineData("g-old", "", "g-new")]      // emptied in an existing row, and CSI gave it a new one
    [InlineData("g-old", "", "g-old")]      // emptied, and CSI kept the old one
    [InlineData("g-old", "g-own", "g-new")] // written by the agent, and CSI stored another
    [InlineData("g-old", "g-own", "")]
    [InlineData("g-old", "g-old", "g-new")] // untouched, and CSI changed it
    public void AGuidIsNeverADifferenceOfTheModel(string before, string sent, string back)
    {
        TableField[] fields = [new("Name", "Name", null, true), new("Type", "Type", null, true), new("GUID", "GUID", null, true)];
        string[] other = ["P2", "Red", "g-2"];
        var check = Compare(fields, [["P1", "Yellow", before], other], [["P1", "Yellow", sent], other], [["P1", "Yellow", back], other]);
        Assert.True(check.Verified);
        Assert.Empty(check.Known);
        Assert.Empty(check.NotApplied);
        var cell = Assert.Single(check.Rounded);
        Assert.Equal(("P1", "GUID", sent, back, ReadBack.InternalId), (cell.Row, cell.Field, cell.Submitted, cell.ReadBack, cell.Note));
        // The values next to it are judged as always.
        Assert.Equal("Type", Assert.Single(Compare(fields, [["P1", "Yellow", before], other], [["P1", "Yellow", sent], other], [["P1", "Green", back], other]).Mismatches).Field);
    }

    [Fact]
    public void TheOnlyRowOfASettingsTableIsComparedWithItself()
    {
        // SAP2000 27.1.0 "Program Control": it refused the steel code, which is the first column, and took the concrete code.
        TableField[] fields = [new("SteelCode", "Steel", null, true), new("ConcCode", "Concrete", null, true)];
        var check = Compare(fields, [["Old steel", "Old concrete"]], [["New steel", "New concrete"]], [["Old steel", "New concrete"]]);
        Assert.Empty(check.MissingRows);
        Assert.Empty(check.Mismatches);
        var cell = Assert.Single(check.NotApplied);
        Assert.Equal(("SteelCode", "New steel", "Old steel", ReadBack.NotTaken + ReadBack.OldStays), (cell.Field, cell.Submitted, cell.ReadBack, cell.Note));
    }

    [Fact]
    public void ANewRowCsiReportedAndSkippedIsNotAddedAndEveryOtherAbsentRowIsMissing()
    {
        // ETABS 23.3.2 skips a group assignment of the type Frame (it has to be Line) and says so in its import log.
        TableField[] members = [new("GroupName", "Group Name", null, true), new("ObjectType", "Object Type", null, true), new("UniqueName", "Object Unique Name", null, true)];
        string[] line = ["G1", "Line", "1"], frame = ["G1", "Frame", "2"];
        var check = Compare(members, [line], [line, frame], [line], "Group Assignments", refused: [1]);
        Assert.Equal(["row 2 (G1)"], check.NotAddedRows);
        Assert.Empty(check.MissingRows);
        Assert.False(check.NeedsApproval);
        Assert.False(check.SubmittedRowsPresent);
        // Without a word from CSI the same row is missing.
        var silent = Compare(members, [line], [line, frame], [line], "Group Assignments");
        Assert.Equal((1, 0, true), (silent.MissingRows.Length, silent.NotAddedRows.Length, silent.NeedsApproval));
        // A message about another row does not excuse it either.
        Assert.True(Compare(members, [line], [line, frame], [line], "Group Assignments", refused: [0]).NeedsApproval);

        // A row that existed is a loss whatever CSI said: ETABS 23.3.2 deletes a load pattern whose new type it does not know.
        var lost = Compare(Patterns, [Dead, Live], [Dead, With(Live, 1, "Earthquake")], [Dead], refused: [1]);
        Assert.Equal(["Live"], lost.MissingRows);
        Assert.Empty(lost.NotAddedRows);
        Assert.True(lost.NeedsApproval);
        // So is a refused row in an edit that left an existing row out: it can be that row under another name.
        var renamed = Compare(members, [line], [["G2", "Frame", "1"]], [], "Group Assignments", refused: [0]);
        Assert.Equal((1, 0), (renamed.MissingRows.Length, renamed.NotAddedRows.Length));
        // A message about a row that arrived changes nothing.
        Assert.True(Compare(Patterns, [Dead], [Dead, NewLive], [Dead, With(NewLive, 3, "g-new")], refused: [1]).Verified);
    }

    [Fact]
    public void LargeTablesAreComparedQuickly()
    {
        TableField[] members = [new("GroupName", "Group", null, true), new("ObjectType", "Type", null, true), new("ObjectLabel", "Label", null, true)];
        string[][] rows = Enumerable.Range(0, 50_000).Select(i => new[] { "G1", "Frame", $"{i}" }).ToArray();
        string[][] points = Enumerable.Range(1, 50_000).Select(i => new[] { "F1", $"{i}", "2.5" }).ToArray();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(Compare(members, [], rows, [.. rows.Reverse()], "Group Assignments").Verified);
        Assert.Equal(50_000, Compare(Curve, points, points, [.. points.Select(p => With(p, 2, "2500"))]).Mismatches.Length);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"{clock.Elapsed}");
    }

    [Fact]
    public void OtherRowsAreKeptOnlyWhenUnchangedFromBeforeTheApply()
    {
        // SAP2000 keeps a material that is in use and also adds default materials of its own.
        string[] steel = ["Q355", "Steel", "1", "g-q355"], tendon = ["Tendon", "Tendon", "1", "g-new"], copy = ["Q355-1", "Steel", "1", "g-copy"];
        var check = Compare(Patterns, [Dead, steel], [Dead], [Dead, tendon, steel, copy]);
        Assert.True(check.SubmittedRowsPresent);
        Assert.False(check.Verified);
        Assert.Equal(["Q355"], check.KeptRows);
        Assert.Equal(["Tendon", "Q355-1"], check.AddedRows);
        Assert.False(Compare(Patterns, [Dead, steel], [Dead], [Dead, With(steel, 2, "2")]).SubmittedRowsPresent);
        Assert.False(Compare(Patterns, [Dead, steel], [Dead], [With(Dead, 2, "2"), steel]).SubmittedRowsPresent);
        Assert.Equal(["Live"], Compare(Patterns, [Dead, Live], [Dead, Live], [Dead]).MissingRows);
    }
}
