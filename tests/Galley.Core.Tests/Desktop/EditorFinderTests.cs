using Galley.Desktop.Services;

namespace Galley.Core.Tests.Desktop;

public class EditorFinderTests
{
    private static readonly string Bin = Path.Combine("X:", "tools");
    private static readonly string CodeCmd = Path.Combine(Bin, "code.cmd");
    private static readonly string CursorExe = Path.Combine("F:", "Programy", "cursor", "Cursor.exe");

    private static string? Find(string? configured, string[] files, string[]? usual = null, string[]? running = null) =>
        EditorFinder.Find(configured, files.Contains, [Bin], usual ?? [], () => running ?? []);

    [Fact]
    public void An_editor_named_by_the_owner_is_found_on_path_or_by_its_full_path_and_nothing_else_is_tried()
    {
        Assert.Equal(CodeCmd, Find("code", [CodeCmd]));
        Assert.Equal(CursorExe, Find($"\"{CursorExe}\"", [CursorExe]));
        Assert.Null(Find("zed", [CodeCmd], running: [CursorExe])); // he named another one: not found is said, not replaced
    }

    [Fact]
    public void Without_a_name_it_is_vs_code_or_cursor_on_path_then_the_usual_places_then_one_that_is_running()
    {
        Assert.Equal(CodeCmd, Find(null, [CodeCmd, CursorExe], running: [CursorExe]));
        Assert.Equal(CursorExe, Find("", [CursorExe], usual: [CursorExe]));
        Assert.Equal(CursorExe, Find(null, [CursorExe], running: [CursorExe])); // installed on another drive, on no list, but open
        Assert.Null(Find(null, []));
    }
}
