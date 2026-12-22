// The sidebar search's state and actions (mirror of App/Explorer/SearchModel.swift): the fields, the live run over the
// Explorer's open folder (TextSearch, off the UI thread), its results as flattened rows, and the clicks and keys on them.
// The app's search view draws it.
using FlyPad.Core.Explorer;

namespace FlyPad.Core.Search;

/// <summary>
/// The search in the Explorer's open folder. Any field change runs it again <see cref="Debounce"/> later; a new run cancels
/// the previous one, whose late batches are dropped (generation guard). The walk runs on the thread pool; its batches and
/// its summary come back in order through <c>post</c>. Created by the app after the <see cref="ExplorerController"/>, which
/// it attaches to (<see cref="ExplorerController.Search"/>): the explorer clears it when the folder closes or changes and
/// runs it when the Search view shows.
/// <para>Every member is called on the UI thread, and every callback and event comes there (through <c>post</c>).</para>
/// </summary>
public sealed class SearchController
{
    /// <summary>The wait after a field change before the search runs.</summary>
    public static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// One line of the results: a file's header, or one of its matches (<see cref="Match.Index"/> in its file's matches).
    /// Ids hold no NUL (GTK keys): a header's id is its absolute path, a match's "&lt;index&gt;:&lt;path&gt;", which starts
    /// with a digit where an absolute path never does ("/", a drive letter or "\\"), so no two rows share one.
    /// </summary>
    public abstract record Row
    {
        private Row() { }

        public abstract TextSearch.FileResult File { get; }

        public abstract string Id { get; }

        public sealed record Header(TextSearch.FileResult Result) : Row
        {
            public override TextSearch.FileResult File => Result;

            public override string Id => Result.Path;
        }

        public sealed record Match(TextSearch.FileResult Result, int Index) : Row
        {
            public override TextSearch.FileResult File => Result;

            public override string Id => $"{Index}:{Result.Path}";
        }
    }

    /// <summary>One line of the status under the fields: the summary, the "results limited" note, or an error.</summary>
    public sealed record StatusLine(string Text, bool IsError);

    private readonly ExplorerController _explorer;
    private readonly Action<Action> _post;
    private readonly Func<TimeSpan, Action, IDisposable> _schedule;
    private readonly Action<string, TextSearch.LineMatch, bool> _openAt;
    private readonly List<TextSearch.FileResult> _results = [];
    private readonly HashSet<string> _collapsed = new(StringComparer.Ordinal);
    private string _query = "";
    private bool _matchCase;
    private bool _wholeWord;
    private bool _useRegex;
    private string _include = "";
    private string _exclude = "";
    private bool _useIgnore = true;
    private string? _selection;
    private IDisposable? _debounce;
    private CancellationTokenSource? _run;
    /// <summary>Bumped at every field change, run and clear: a batch or summary of an earlier run is dropped.</summary>
    private int _generation;
    private bool _changePosted;

    /// <param name="explorer">The explorer whose open folder is searched; this controller attaches to it.</param>
    /// <param name="post">Runs an action on the UI thread, after the ones posted before it.</param>
    /// <param name="schedule">Runs an action on the UI thread after a delay; disposing the result cancels it.</param>
    /// <param name="openAt">
    /// Opens a match (file path, match, permanent): false = the preview tab with the keyboard kept in the results, true = a
    /// permanent tab with the keyboard in the editor; once the tab's content is ready the app calls the page's revealMatch.
    /// </param>
    public SearchController(ExplorerController explorer, Action<Action> post, Func<TimeSpan, Action, IDisposable> schedule,
        Action<string, TextSearch.LineMatch, bool> openAt)
    {
        _explorer = explorer;
        _post = post;
        _schedule = schedule;
        _openAt = openAt;
        explorer.Search = this;
    }

    public string Query
    {
        get => _query;
        set => Set(ref _query, value);
    }

    public bool MatchCase
    {
        get => _matchCase;
        set => Set(ref _matchCase, value);
    }

    public bool WholeWord
    {
        get => _wholeWord;
        set => Set(ref _wholeWord, value);
    }

    public bool UseRegex
    {
        get => _useRegex;
        set => Set(ref _useRegex, value);
    }

    /// <summary>"files to include": comma-separated globs (<see cref="SearchGlob"/>).</summary>
    public string Include
    {
        get => _include;
        set => Set(ref _include, value);
    }

    /// <summary>"files to exclude": comma-separated globs (<see cref="SearchGlob"/>).</summary>
    public string Exclude
    {
        get => _exclude;
        set => Set(ref _exclude, value);
    }

    /// <summary>"Use Exclude Settings and Ignore Files".</summary>
    public bool UseIgnore
    {
        get => _useIgnore;
        set => Set(ref _useIgnore, value);
    }

    /// <summary>The files with matches so far, in the walk's order.</summary>
    public IReadOnlyList<TextSearch.FileResult> Results => _results;

    public int MatchCount { get; private set; }

    /// <summary>The last run stopped at <see cref="TextSearch.Options.MaxMatches"/>.</summary>
    public bool Limited { get; private set; }

    /// <summary>Why the last run could not run (invalid regex) or stopped early (a regex or pattern timeout; what it found before stays).</summary>
    public string? Error { get; private set; }

    /// <summary>From a field change until the run it starts has finished (debounce and walk).</summary>
    public bool Running { get; private set; }

    /// <summary>The last run finished (not cancelled): "No results found." may show.</summary>
    public bool Finished { get; private set; }

    /// <summary>Files (paths) whose matches are hidden (their header was clicked).</summary>
    public IReadOnlySet<string> Collapsed => _collapsed;

    /// <summary>The selected row's id (↑↓, clicks).</summary>
    public string? Selection
    {
        get => _selection;
        set
        {
            if (_selection == value) return;
            _selection = value;
            NotifyChanged();
        }
    }

    /// <summary>Ctrl+Shift+F asked for the query field to take the keyboard (text selected); the view sets it back to false once done (no <see cref="Changed"/>).</summary>
    public bool QueryFocusRequested { get; set; }

    /// <summary>The results flattened: each file's header, then its matches unless it is collapsed.</summary>
    public IReadOnlyList<Row> Rows
    {
        get
        {
            var rows = new List<Row>();
            foreach (var file in _results)
            {
                rows.Add(new Row.Header(file));
                if (_collapsed.Contains(file.Path)) continue;
                for (var i = 0; i < file.Matches.Count; i++) rows.Add(new Row.Match(file, i));
            }
            return rows;
        }
    }

    /// <summary>
    /// The status under the fields (none for an empty query): "N results in M files" or "No results found.", the
    /// "results limited" note, and the error.
    /// </summary>
    public IReadOnlyList<StatusLine> Status
    {
        get
        {
            if (_query.Length == 0) return [];
            var lines = new List<StatusLine>();
            var files = _results.Count;
            if (MatchCount > 0)
                lines.Add(new StatusLine($"{MatchCount} {(MatchCount == 1 ? "result" : "results")} in {files} {(files == 1 ? "file" : "files")}", false));
            else if (Finished && Error is null)
                lines.Add(new StatusLine("No results found.", false));
            if (Limited) lines.Add(new StatusLine($"Results limited to the first {new TextSearch.Options().MaxMatches:N0} matches.", false));
            if (Error is { } error) lines.Add(new StatusLine(error, true));
            return lines;
        }
    }

    /// <summary>The state changed (raised through <c>post</c>, once for the changes made before it runs).</summary>
    public event Action? Changed;

    // Running

    /// <summary>The Search view showed again (or a folder opened under it), or Enter in the query: runs now.</summary>
    public void Refresh()
    {
        _debounce?.Dispose();
        _debounce = null;
        Run();
    }

    /// <summary>The folder closed or changed: no results, nothing running; the fields stay.</summary>
    public void Clear()
    {
        Cancel();
        Running = false;
        Reset();
        NotifyChanged();
    }

    public void RequestQueryFocus()
    {
        QueryFocusRequested = true;
        NotifyChanged();
    }

    // Clicks and keys

    /// <summary>
    /// A single click: the row is selected; a header collapses or expands its file, a match opens as the preview tab at the
    /// match (the results keep the keyboard).
    /// </summary>
    public void Click(Row row)
    {
        Selection = row.Id;
        switch (row)
        {
            case Row.Header header:
                ToggleCollapsed(header.Result.Path);
                break;
            case Row.Match match:
                Open(match, permanent: false);
                break;
        }
    }

    /// <summary>A double click (added to the single click): a match's tab becomes permanent and the editor takes the keyboard.</summary>
    public void DoubleClick(Row row)
    {
        if (row is Row.Match match) Open(match, permanent: true);
    }

    /// <summary>↓ (<paramref name="offset"/> 1) and ↑ (-1); with nothing selected, the first or the last row.</summary>
    public void MoveSelection(int offset)
    {
        var rows = Rows;
        if (rows.Count == 0) return;
        var current = IndexOfSelection(rows);
        var index = current >= 0 ? Math.Clamp(current + offset, 0, rows.Count - 1) : offset > 0 ? 0 : rows.Count - 1;
        Selection = rows[index].Id;
    }

    /// <summary>Enter: a match opens as a permanent tab with the keyboard in the editor; a header collapses or expands.</summary>
    public void OpenSelection()
    {
        var rows = Rows;
        var index = IndexOfSelection(rows);
        if (index < 0) return;
        switch (rows[index])
        {
            case Row.Header header:
                ToggleCollapsed(header.Result.Path);
                break;
            case Row.Match match:
                Open(match, permanent: true);
                break;
        }
    }

    // Helpers

    private void Set<T>(ref T field, T value)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Schedule();
        NotifyChanged();
    }

    /// <summary>A field changed: the running search stops now, the new one runs after <see cref="Debounce"/> (an empty query clears at once).</summary>
    private void Schedule()
    {
        Cancel();
        if (_query.Length == 0 || _explorer.Root is null)
        {
            Run();
            return;
        }
        Running = true;
        var generation = _generation;
        _debounce = _schedule(Debounce, () =>
        {
            if (generation == _generation) Run();
        });
    }

    /// <summary>Stops the debounce and the run (their late posts are dropped); raises nothing (the explorer's Dispose).</summary>
    internal void Cancel()
    {
        _debounce?.Dispose();
        _debounce = null;
        _run?.Cancel();
        _run = null;
        _generation++;
    }

    /// <summary>Starts a run with the current fields; an empty query or no folder only clears.</summary>
    private void Run()
    {
        Cancel();
        Reset();
        NotifyChanged();
        var generation = _generation;
        if (_explorer.Root is not { } root || _query.Length == 0)
        {
            Running = false;
            return;
        }
        TextSearch.Matcher matcher;
        try
        {
            matcher = new TextSearch.Matcher(_query, _matchCase, _wholeWord, _useRegex);
        }
        catch (TextSearch.InvalidRegexException error)
        {
            Error = error.Message;
            Running = false;
            Finished = true;
            return;
        }
        var options = new TextSearch.Options
        {
            UseIgnore = _useIgnore,
            Include = new SearchGlob(_include),
            Exclude = new SearchGlob(_exclude),
        };
        Running = true;
        var run = _run = new CancellationTokenSource();
        var cancellation = run.Token;
        Task.Run(() =>
        {
            // An unexpected throw still finishes the run (empty summary), so Running never stays on.
            var summary = new TextSearch.Summary();
            try
            {
                summary = TextSearch.Search(root, matcher, options, cancellation,
                    batch => _post(() => Append(batch, generation)));
            }
            finally
            {
                // Through post too, so it lands after every batch.
                _post(() => Finish(summary, generation));
            }
        }, cancellation);
    }

    private void Append(IReadOnlyList<TextSearch.FileResult> batch, int generation)
    {
        if (generation != _generation) return;
        _results.AddRange(batch);
        MatchCount += batch.Sum(file => file.Matches.Count);
        NotifyChanged();
    }

    private void Finish(TextSearch.Summary summary, int generation)
    {
        if (generation != _generation) return;
        Running = false;
        Finished = true;
        Limited = summary.Limited;
        Error = summary.Failure switch
        {
            TextSearch.Failure.RegexTimeout => "The regular expression took too long on a line.",
            TextSearch.Failure.PatternTimeout => "A file pattern or .gitignore rule took too long",
            _ => null,
        };
        NotifyChanged();
    }

    /// <summary>The results and their state, for a new run or a clear.</summary>
    private void Reset()
    {
        _results.Clear();
        MatchCount = 0;
        Limited = false;
        Error = null;
        Finished = false;
        _collapsed.Clear();
        _selection = null;
    }

    private int IndexOfSelection(IReadOnlyList<Row> rows)
    {
        if (_selection is null) return -1;
        for (var i = 0; i < rows.Count; i++)
            if (rows[i].Id == _selection) return i;
        return -1;
    }

    private void ToggleCollapsed(string path)
    {
        if (!_collapsed.Remove(path)) _collapsed.Add(path);
        NotifyChanged();
    }

    private void Open(Row.Match row, bool permanent)
    {
        if (row.Index < 0 || row.Index >= row.Result.Matches.Count) return;
        _openAt(row.Result.Path, row.Result.Matches[row.Index], permanent);
    }

    private void NotifyChanged()
    {
        if (_changePosted) return;
        _changePosted = true;
        _post(() =>
        {
            _changePosted = false;
            Changed?.Invoke();
        });
    }
}
