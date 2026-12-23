using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace MyIDE;

// Ignored: in a work tree, but left out of source control by a .gitignore.
public enum GitFileState { None, Unchanged, Changed, Ignored }

internal sealed record GitChange(string FullPath, string RelativePath, string? OriginalPath, bool Staged,
    string Code, bool Untracked)
{
    public string Name => Path.GetFileName(FullPath);
    public string Directory => Path.GetDirectoryName(RelativePath.Replace('/', '\\')) ?? "";
    // A file git does not follow yet, which has no earlier version, is listed apart from the changes.
    public string Section => Staged ? "Staged Changes" : Untracked ? "Unversioned" : "Changes";
    // How deep the file sits in the tree of the list.
    public int Depth { get; set; }
    // Past the folder icon of the rows above, so a file name lines up with the directory names beside it.
    public System.Windows.Thickness Indent => new(Depth * 16 + 32, 0, 0, 0);
    // The heading of the section in the list, with its number of files.
    public string Group { get; set; } = "";
}

// A row that only says something, in a section that has no file to show.
internal sealed record GitNote(string Text, string Group);

// The one row of a section that is folded.
internal sealed record GitFolded(string Group);

// A directory row in the tree of changes. Name can span several directories that hold nothing else.
internal sealed record GitFolder(string Name, int Depth, string Section, string Path, string Group, bool Folded = false)
{
    public string Arrow => Folded ? "▸" : "▾";
    public System.Windows.Thickness Indent => new(Depth * 16, 0, 0, 0);
}

// The remotes of a repository, and the remote and branch a push goes to unless the user says otherwise.
internal sealed record PushTarget(IReadOnlyList<string> Remotes, string Remote, string Branch);

// A file that a commit changed, with the letter git gives the change: M, A, D, R…
internal sealed record CommitFile(string Code, string Path);

internal sealed record GitCommit(string Id, string Author, DateTime Date, string Message, IReadOnlyList<string> Tags)
{
    public string DateText => Date.ToString("yyyy-MM-dd tt h:mm:ss");
}

// AutoCrlf: the core.autocrlf value in effect for the repository, from whichever config level sets it;
// null when none does.
internal sealed record GitChanges(string Root, string Branch, IReadOnlyList<GitChange> Staged,
    IReadOnlyList<GitChange> Files, string? AutoCrlf = null);

internal static class GitStatus
{
    private sealed record Repository(HashSet<string> Tracked, HashSet<string> Changed, string[] ChangedFolders)
    {
        public GitFileState StateOf(string relativePath) =>
            Changed.Contains(relativePath) ||
            ChangedFolders.Any(folder => relativePath.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                ? GitFileState.Changed
                : Tracked.Contains(relativePath) ? GitFileState.Unchanged : GitFileState.None;
    }

    // Files outside any work tree, and everything when git is unavailable, report None.
    public static async Task<GitFileState[]> ReadAsync(IReadOnlyList<string> paths, CancellationToken token)
    {
        var roots = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var repositories = new Dictionary<string, Repository?>(StringComparer.OrdinalIgnoreCase);
        var states = new GitFileState[paths.Count];
        // What git neither follows nor lists as new, by repository: asked about below.
        var unknown = new Dictionary<string, List<(int Index, string Relative)>>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < paths.Count; index++)
        {
            try
            {
                var path = Path.GetFullPath(paths[index]);
                if (FindRoot(Path.GetDirectoryName(path), roots) is not { } root)
                    continue;

                if (!repositories.TryGetValue(root, out var repository))
                    repositories[root] = repository = await ReadRepositoryAsync(root, token);
                if (repository is null)
                    continue;
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                states[index] = repository.StateOf(relative);
                if (states[index] == GitFileState.None)
                {
                    if (!unknown.TryGetValue(root, out var list))
                        unknown[root] = list = [];
                    list.Add((index, relative));
                }
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
            {
            }
        }
        foreach (var (root, list) in unknown)
        {
            // It answers with the paths a .gitignore leaves out, and ends with 1 when there is none.
            if (await RunAsync(root, string.Join('\0', list.Select(item => item.Relative)) + "\0", token,
                    "check-ignore", "-z", "--stdin") is not { ExitCode: 0 } result)
                continue;
            var ignored = new HashSet<string>(result.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries),
                StringComparer.OrdinalIgnoreCase);
            foreach (var (index, relative) in list)
            {
                if (ignored.Contains(relative))
                    states[index] = GitFileState.Ignored;
            }
        }
        return states;
    }

    // A tag on the commit: with a message an annotated one, without a lightweight one.
    public static async Task<(bool Succeeded, string Message)> TagAsync(string root, string name, string commit, string message,
        CancellationToken token) =>
        Describe(await RunAsync(root, null, token, message.Length > 0
            ? ["tag", "-a", "-m", message, "--", name, commit] : ["tag", "--", name, commit]));

    // Pushes one tag to the remote a push of the branch goes to.
    public static async Task<(bool Succeeded, string Message)> PushTagAsync(string root, string name, CancellationToken token)
    {
        if (await ReadPushTargetAsync(root, token) is not { Remote.Length: > 0 } target)
            return (false, "푸시할 원격 저장소가 없습니다.");
        return Describe(await RunAsync(root, null, token, "push", target.Remote, $"refs/tags/{name}"));
    }

    // "git add -f" of one file: it is followed from now on although a .gitignore leaves it out.
    public static async Task<(bool Succeeded, string Message)> AddIgnoredAsync(string path, CancellationToken token)
    {
        path = Path.GetFullPath(path);
        if (FindRoot(Path.GetDirectoryName(path), []) is not { } root)
            return (false, "Git 저장소 안의 파일이 아닙니다.");
        return Describe(await RunAsync(root, null, token, "add", "-f", "--", Path.GetRelativePath(root, path).Replace('\\', '/')));
    }

    // Whether the directory is in a working tree already.
    public static bool IsInRepository(string directory) => FindRoot(Path.GetFullPath(directory), []) is not null;

    // Makes a repository in the directory, with a .gitignore of the usual entries when it has none.
    public static async Task<(bool Succeeded, string Message)> InitializeAsync(string directory, CancellationToken token)
    {
        var result = Describe(await RunAsync(directory, null, token, "init"));
        if (!result.Succeeded)
            return result;
        try
        {
            var ignore = Path.Combine(directory, ".gitignore");
            if (!File.Exists(ignore))
                await File.WriteAllTextAsync(ignore, DefaultIgnore.ReplaceLineEndings("\n"), new System.Text.UTF8Encoding(false), token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (false, $"저장소는 만들었지만 .gitignore를 쓰지 못했습니다.\n{error.Message}");
        }
        return result;
    }

    private const string DefaultIgnore = """
        # Build results
        [Bb]in/
        [Oo]bj/
        [Dd]ebug/
        [Rr]elease/
        x64/
        x86/
        [Aa][Rr][Mm]64/
        publish/
        artifacts/

        # Visual Studio, Rider, VS Code
        .vs/
        .idea/
        .vscode/
        *.user
        *.suo
        *.userprefs
        *.sln.docstates

        # NuGet
        *.nupkg
        *.snupkg
        packages/
        project.lock.json

        # C++
        *.obj
        *.pdb
        *.ilk
        *.ipch
        *.pch
        *.tlog
        *.VC.db
        *.VC.opendb

        # Go, Python
        __pycache__/
        *.py[cod]
        .venv/
        venv/
        requirements.txt
        *.test
        *.out

        # Logs, temporary and local files
        *.log
        *.tmp
        *.bak
        *.swp
        .env
        .env.*
        .claude.conv.*
        /.myide
        Thumbs.db
        .DS_Store

        """;

    private static string? FindRoot(string? directory, Dictionary<string, string?> roots)
    {
        if (directory is null)
            return null;
        if (roots.TryGetValue(directory, out var known))
            return known;

        // A worktree or submodule has a .git file instead of a directory.
        var marker = Path.Combine(directory, ".git");
        var root = Directory.Exists(marker) || File.Exists(marker)
            ? directory
            : FindRoot(Path.GetDirectoryName(directory), roots);
        roots[directory] = root;
        return root;
    }

    private static async Task<Repository?> ReadRepositoryAsync(string root, CancellationToken token)
    {
        if (await ReadOutputAsync(root, token, "ls-files", "-z") is not { } tracked ||
            await ReadOutputAsync(root, token, "status", "--porcelain=v1", "-z") is not { } status)
            return null;

        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new List<string>();
        foreach (var (_, path, _) in ParseStatus(status))
        {
            if (path.EndsWith('/'))
                folders.Add(path);
            else
                changed.Add(path);
        }
        return new Repository(
            new HashSet<string>(tracked.Split('\0', StringSplitOptions.RemoveEmptyEntries),
                StringComparer.OrdinalIgnoreCase),
            changed, folders.ToArray());
    }

    // Changes of the repository that contains the solution file; null when there is none or git fails.
    public static async Task<GitChanges?> ReadChangesAsync(string solutionPath, CancellationToken token)
    {
        if (FindRoot(Path.GetDirectoryName(Path.GetFullPath(solutionPath)), []) is not { } root ||
            await ReadOutputAsync(root, token, "status", "--porcelain=v1", "-z", "-b", "--untracked-files=all")
                is not { } status)
            return null;

        var branch = "";
        var staged = new List<GitChange>();
        var files = new List<GitChange>();
        foreach (var (code, path, original) in ParseStatus(status))
        {
            if (code == "##")
            {
                branch = path.StartsWith("No commits yet on ", StringComparison.Ordinal) ? path[18..] : path;
                var upstream = branch.IndexOf("...", StringComparison.Ordinal);
                if (upstream >= 0)
                    branch = branch[..upstream];
                continue;
            }

            var fullPath = Path.Combine(root, path.Replace('/', '\\'));
            if (code == "??")
                files.Add(new GitChange(fullPath, path, null, false, "A", true));
            else if (code is "DD" or "AA" || code.Contains('U'))
                files.Add(new GitChange(fullPath, path, null, false, "U", false));
            else
            {
                // X is the index state and Y the work tree state, so one file can be in both lists.
                if (code[0] != ' ')
                    staged.Add(new GitChange(fullPath, path, original, true, code[..1], false));
                if (code[1] != ' ')
                    files.Add(new GitChange(fullPath, path, null, false, code[1..], false));
            }
        }
        // Fails when the setting is absent, which leaves null.
        var autoCrlf = (await ReadOutputAsync(root, token, "config", "--get", "core.autocrlf"))?.Trim();
        return new GitChanges(root, branch, staged, files, autoCrlf is { Length: > 0 } ? autoCrlf : null);
    }

    // Commits what is staged; stageAll first stages everything, including untracked files.
    public static async Task<(bool Succeeded, string Message)> CommitAsync(string root, string message,
        bool stageAll, CancellationToken token)
    {
        if (stageAll)
        {
            var added = await RunAsync(root, null, token, "add", "-A");
            if (added is not { ExitCode: 0 })
                return Describe(added);
        }
        return Describe(await RunAsync(root, message, token, "commit", "-F", "-"));
    }

    // Whether the commit is the one the current branch is at.
    public static async Task<bool> IsHeadAsync(string root, string commit, CancellationToken token) =>
        await ReadOutputAsync(root, token, "rev-parse", "HEAD") is { } head &&
        await ReadOutputAsync(root, token, "rev-parse", $"{commit}^{{commit}}") is { } other && head.Trim() == other.Trim();

    // Whether a branch of a remote holds the commit, as far as the last fetch knows.
    public static async Task<bool> IsPushedAsync(string root, string commit, CancellationToken token) =>
        await ReadOutputAsync(root, token, "branch", "-r", "--contains", commit) is { } branches &&
        !string.IsNullOrWhiteSpace(branches);

    // Gives the last commit of the current branch another message. What is staged stays staged and
    // is not taken into the commit; the author and the date of the commit stay as they were.
    public static async Task<(bool Succeeded, string Message)> AmendMessageAsync(string root, string commit,
        string message, CancellationToken token)
    {
        if (!await IsHeadAsync(root, commit, token))
            return (false, "현재 브랜치의 마지막 커밋이 아닙니다. 그 사이에 커밋이 바뀌었으면 목록을 새로 고치세요.");
        return Describe(await RunAsync(root, message, token, "commit", "--amend", "--only", "--allow-empty", "-F", "-"));
    }

    // Commits that touched the file, newest first, following renames; null when git fails.
    public static async Task<IReadOnlyList<GitCommit>?> ReadHistoryAsync(string root, GitChange change,
        CancellationToken token)
    {
        // A staged rename has no history under its new name yet.
        if (await ReadOutputAsync(root, token, "log", "--follow", "--abbrev=8", "--decorate-refs=refs/tags",
                "--format=%h%x1f%an%x1f%aI%x1f%D%x1f%s%x1e", "--", change.OriginalPath ?? change.RelativePath)
            is not { } log)
            return null;

        return ParseLog(log);
    }

    public const int RepositoryHistoryLimit = 5000;

    // The newest commits of the current branch, with the branches and tags that point at them; null when git fails.
    public static async Task<IReadOnlyList<GitCommit>?> ReadRepositoryHistoryAsync(string root, CancellationToken token) =>
        await ReadOutputAsync(root, token, "log", "-n", RepositoryHistoryLimit.ToString(), "--abbrev=8",
            "--decorate-refs=refs/heads", "--decorate-refs=refs/remotes", "--decorate-refs=refs/tags",
            "--format=%h%x1f%an%x1f%aI%x1f%D%x1f%s%x1e") is { } log ? ParseLog(log) : null;

    // The whole messages of the commits, oldest first: what a squash of them starts its message from.
    // The commits are given newest first; null when git fails.
    public static async Task<string?> ReadMessagesAsync(string root, IReadOnlyList<string> commits,
        CancellationToken token)
    {
        var messages = new List<string>();
        foreach (var commit in commits.Reverse())
        {
            if (await ReadOutputAsync(root, token, "log", "-1", "--format=%B", commit) is not { } message)
                return null;
            messages.Add(message.Trim());
        }
        return string.Join("\n\n", messages);
    }

    // Replaces commits that follow one another, given newest first, with one commit that has their combined
    // changes. The commits after them on the current branch are rebuilt on top of it.
    public static async Task<(bool Succeeded, string Message)> SquashAsync(string root, IReadOnlyList<string> commits,
        string message, CancellationToken token)
    {
        var (newest, oldest) = (commits[0], commits[^1]);
        if (await ReadOutputAsync(root, token, "rev-list", "--parents", $"{oldest}^..{newest}") is not { } listed)
            return (false, "선택한 커밋을 읽을 수 없습니다. 저장소의 첫 커밋은 합칠 수 없습니다.");

        // One line per commit, "<id> <parent>": a second parent is a merge, and any other count means
        // the selection is not a single line of history.
        var lines = listed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length != commits.Count ||
            lines.Where((line, index) => line.Split(' ').Length != 2 ||
                !line.StartsWith(commits[index], StringComparison.OrdinalIgnoreCase)).Any())
            return (false, "부모-자식으로 바로 이어지는 커밋만 합칠 수 있습니다. 병합 커밋은 포함할 수 없습니다.");

        if (await RunAsync(root, null, token, "merge-base", "--is-ancestor", newest, "HEAD") is not { ExitCode: 0 })
            return (false, "현재 브랜치에 속한 커밋만 합칠 수 있습니다.");
        if (await ReadOutputAsync(root, token, "rev-parse", "HEAD") is not { } head ||
            await ReadOutputAsync(root, token, "rev-parse", newest) is not { } last)
            return (false, "현재 커밋을 확인할 수 없습니다.");

        // The new commit has the files of the newest one and the parent of the oldest one.
        var created = await RunAsync(root, message, token, "commit-tree", $"{newest}^{{tree}}", "-p", $"{oldest}^",
            "-F", "-");
        if (created is not { ExitCode: 0 })
            return Describe(created);

        var squashed = created.Output.Trim();
        if (head.Trim() == last.Trim())
        {
            // Nothing comes after: the branch moves to the new commit, with the files and the index as they are.
            return Describe(await RunAsync(root, null, token, "reset", "--soft", squashed));
        }

        // The files of the new commit equal those of the newest one, so replaying what follows cannot conflict.
        var rebased = await RunAsync(root, null, token, "rebase", "--autostash", "--rebase-merges", "--onto",
            squashed, newest);
        if (rebased is not { ExitCode: 0 })
            await RunAsync(root, null, token, "rebase", "--abort");
        return Describe(rebased);
    }

    private static List<GitCommit> ParseLog(string log)
    {
        var commits = new List<GitCommit>();
        foreach (var record in log.Split('\x1e', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = record.Trim('\r', '\n').Split('\x1f');
            if (fields.Length != 5 || !DateTimeOffset.TryParse(fields[2], out var date))
                continue;

            // "HEAD -> master, tag: v1" names the branch that is checked out and a tag.
            var names = fields[3].Split(", ", StringSplitOptions.RemoveEmptyEntries)
                .Select(name => name.StartsWith("tag: ", StringComparison.Ordinal) ? name[5..]
                    : name.StartsWith("HEAD -> ", StringComparison.Ordinal) ? name[8..] : name).ToArray();
            commits.Add(new GitCommit(fields[0], fields[1], date.LocalDateTime, fields[4], names));
        }
        return commits;
    }

    // The text of a file in a commit ("HEAD") or in the index (""): empty when it does not exist there,
    // null when it is not text.
    public static async Task<string?> ReadTextAsync(string root, string revision, string path,
        CancellationToken token)
    {
        // Latin-1 maps bytes to chars one to one, which keeps the file's own encoding intact for decoding.
        var result = await RunAsync(root, null, token, Encoding.Latin1, "show", $"{revision}:{path}");
        return result is { ExitCode: 0 }
            ? EditorFile.Decode(Encoding.Latin1.GetBytes(result.Output))?.Text : "";
    }

    // Pushes the current branch, pulling first for a sync. A branch without an upstream is published instead.
    public static async Task<(bool Succeeded, string Message)> PushAsync(string root, bool pullFirst,
        CancellationToken token)
    {
        if (await RunAsync(root, null, token, "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}")
            is { ExitCode: 0 })
        {
            if (pullFirst)
            {
                var pulled = await RunAsync(root, null, token, "pull", "--no-edit");
                if (pulled is not { ExitCode: 0 })
                    return Describe(pulled);
            }
            return Describe(await RunAsync(root, null, token, "push"));
        }

        var remotes = (await ReadOutputAsync(root, token, "remote"))?
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        var remote = remotes.Contains("origin") ? "origin" : remotes.Length == 1 ? remotes[0] : null;
        return remote is null
            ? (false, "현재 브랜치에 업스트림이 없고, 푸시할 원격 저장소를 정할 수 없습니다.")
            : Describe(await RunAsync(root, null, token, "push", "-u", remote, "HEAD"));
    }

    // The page of the remote of the repository the directory is in, for a browser.
    public static async Task<(string? Url, string? Problem)> ReadWebUrlAsync(string directory, CancellationToken token)
    {
        if (FindRoot(Path.GetFullPath(directory), []) is not { } root)
            return (null, "Git 저장소가 아닙니다.");
        if (await ReadPushTargetAsync(root, token) is not { Remote.Length: > 0 } target)
            return (null, "원격 저장소가 등록되어 있지 않습니다.");
        var address = (await ReadOutputAsync(root, token, "remote", "get-url", target.Remote))?.Trim();
        return address is { Length: > 0 } && WebUrlOf(address) is { } url
            ? (url, null) : (null, $"원격 저장소의 주소를 웹 주소로 바꿀 수 없습니다. ({address})");
    }

    // "git@github.com:owner/repo.git", "ssh://git@host:22/owner/repo.git" and
    // "https://user@host/owner/repo.git" all as "https://host/owner/repo"; null for what is no such address.
    internal static string? WebUrlOf(string address)
    {
        address = address.Trim();
        string scheme = "https", host, path;
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "ssh" or "git")
        {
            if (uri.Scheme == "http")
                scheme = "http";
            // The port of a web address is that of the site; that of ssh is not.
            host = uri.Scheme is "http" or "https" && !uri.IsDefaultPort ? $"{uri.Host}:{uri.Port}" : uri.Host;
            path = uri.AbsolutePath;
        }
        else if (!address.Contains("://") && address.IndexOf(':') is > 0 and var colon && !address[..colon].Contains('/') &&
                 !address[..colon].Contains('\\') && colon > 1)
        {
            // The form of scp: [user@]host:path
            host = address[(address.LastIndexOf('@', colon) + 1)..colon];
            path = "/" + address[(colon + 1)..].TrimStart('/');
        }
        else
            return null;

        path = path.TrimEnd('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            path = path[..^4];
        var url = $"{scheme}://{host}{path}";
        return host.Length > 0 && path.Length > 1 && Uri.TryCreate(url, UriKind.Absolute, out var web) &&
            web.Scheme is "http" or "https" ? web.AbsoluteUri : null;
    }

    // Where a push from this repository goes by default; null when it has no remote.
    public static async Task<PushTarget?> ReadPushTargetAsync(string root, CancellationToken token)
    {
        var remotes = (await ReadOutputAsync(root, token, "remote"))?
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        if (remotes.Length == 0)
            return null;

        // "origin/main": the remote is the one whose name the upstream starts with.
        var upstream = (await ReadOutputAsync(root, token, "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}"))?.Trim();
        if (upstream is not null &&
            remotes.FirstOrDefault(name => upstream.StartsWith(name + "/", StringComparison.Ordinal)) is { } tracked)
            return new PushTarget(remotes, tracked, upstream[(tracked.Length + 1)..]);

        var branch = (await ReadOutputAsync(root, token, "rev-parse", "--abbrev-ref", "HEAD"))?.Trim();
        return new PushTarget(remotes, remotes.Contains("origin") ? "origin" : remotes[0],
            branch is null or "HEAD" ? "" : branch);
    }

    // The commits up to the given one that the branch of the remote does not have yet, newest first, as far
    // as the last fetch knows; null when git fails.
    public static async Task<IReadOnlyList<GitCommit>?> ReadOutgoingAsync(string root, string remote, string branch,
        string commit, CancellationToken token)
    {
        var known = $"refs/remotes/{remote}/{branch}";
        string[] range = await RunAsync(root, null, token, "rev-parse", "--verify", "--quiet", known) is { ExitCode: 0 }
            ? [$"{known}..{commit}"]
            // A branch the remote does not have yet gets what no branch of the remote has.
            : [commit, "--not", $"--remotes={remote}"];
        return await ReadOutputAsync(root, token, ["log", "-n", "500", "--abbrev=8", "--decorate-refs=refs/tags",
            "--format=%h%x1f%an%x1f%aI%x1f%D%x1f%s%x1e", .. range]) is { } log ? ParseLog(log) : null;
    }

    // The commits of the branch of the remote that the history up to the given commit does not hold, newest
    // first, as far as the last fetch knows: after a squash or an amend of pushed commits these are the old
    // ones, and a push has to replace them. Empty when the push is a fast-forward or the branch is new.
    public static async Task<IReadOnlyList<GitCommit>> ReadReplacedAsync(string root, string remote, string branch,
        string commit, CancellationToken token)
    {
        var known = $"refs/remotes/{remote}/{branch}";
        if (await RunAsync(root, null, token, "rev-parse", "--verify", "--quiet", known) is not { ExitCode: 0 })
            return [];
        return await ReadOutputAsync(root, token, "log", "-n", "500", "--abbrev=8", "--decorate-refs=refs/tags",
            "--format=%h%x1f%an%x1f%aI%x1f%D%x1f%s%x1e", $"{commit}..{known}") is { } log ? ParseLog(log) : [];
    }

    // The files a commit changed; null when git fails.
    public static async Task<IReadOnlyList<CommitFile>?> ReadCommitFilesAsync(string root, string commit,
        CancellationToken token)
    {
        if (await ReadOutputAsync(root, token, "show", "--name-status", "--format=", "-M", commit) is not { } output)
            return null;

        // "M<tab>path", and for a rename "R100<tab>old<tab>new".
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('\t'))
            .Where(fields => fields.Length >= 2 && fields[0].Length > 0)
            .Select(fields => new CommitFile(fields[0][..1], fields[^1]))
            .ToArray();
    }

    // Pushes the history up to a commit to a branch of a remote. tags: "--tags", "--follow-tags" or null.
    public static async Task<(bool Succeeded, string Message)> PushCommitAsync(string root, string remote, string branch,
        string commit, string? tags, bool force, CancellationToken token)
    {
        var arguments = new List<string> { "push" };
        if (tags is not null)
            arguments.Add(tags);
        if (force)
            arguments.Add("--force-with-lease");
        arguments.Add(remote);
        arguments.Add($"{commit}:refs/heads/{branch}");
        return Describe(await RunAsync(root, null, token, [.. arguments]));
    }

    public static async Task<(bool Succeeded, string Message)> StageAsync(string root, GitChange change,
        CancellationToken token) =>
        Describe(await RunAsync(root, null, token, "add", "--", change.RelativePath));

    // Several files at once, a hundred to a command so that its line stays short enough.
    public static async Task<(bool Succeeded, string Message)> StageAsync(string root, IReadOnlyList<string> relativePaths,
        CancellationToken token)
    {
        foreach (var part in relativePaths.Chunk(100))
        {
            var result = Describe(await RunAsync(root, null, token, ["add", "--", .. part]));
            if (!result.Succeeded)
                return result;
        }
        return (true, "");
    }

    public static async Task<(bool Succeeded, string Message)> UnstageAsync(string root, GitChange change,
        CancellationToken token)
    {
        // A staged rename is two index entries; leaving the old path behind would keep a staged delete.
        string[] paths = change.OriginalPath is { } original ? [change.RelativePath, original] : [change.RelativePath];
        return Describe(await RunAsync(root, null, token, ["reset", "-q", "--", .. paths]));
    }

    // Discards the work tree change: an untracked file is deleted, anything else is restored from the index.
    public static async Task<(bool Succeeded, string Message)> UndoAsync(string root, GitChange change,
        CancellationToken token)
    {
        if (!change.Untracked)
            return Describe(await RunAsync(root, null, token, "restore", "--", change.RelativePath));

        try
        {
            File.Delete(change.FullPath);
            return (true, "");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (false, error.Message);
        }
    }

    private static (bool Succeeded, string Message) Describe(GitResult? result) => result is null
        ? (false, "git을 실행할 수 없습니다.")
        : (result.ExitCode == 0, $"{result.Output}\n{result.Errors}".Trim());

    private static IEnumerable<(string Code, string Path, string? Original)> ParseStatus(string status)
    {
        var entries = status.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            if (entry.Length < 4)
                continue;

            // A rename or copy is followed by its original path as a separate entry.
            var renamed = entry[0] != '#' && (entry[0] is 'R' or 'C' || entry[1] is 'R' or 'C');
            yield return (entry[..2], entry[3..], renamed && index + 1 < entries.Length ? entries[index + 1] : null);
            if (renamed)
                index++;
        }
    }

    private sealed record GitResult(int ExitCode, string Output, string Errors);

    private static async Task<string?> ReadOutputAsync(string root, CancellationToken token, params string[] arguments) =>
        await RunAsync(root, null, token, arguments) is { ExitCode: 0 } result ? result.Output : null;

    private static Task<GitResult?> RunAsync(string root, string? input, CancellationToken token,
        params string[] arguments) => RunAsync(root, input, token, Encoding.UTF8, arguments);

    private static async Task<GitResult?> RunAsync(string root, string? input, CancellationToken token,
        Encoding outputEncoding, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = input is not null,
            StandardOutputEncoding = outputEncoding,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // Without a console a terminal credential prompt would wait forever; credential helpers still work.
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (input is not null)
            start.StandardInputEncoding = new UTF8Encoding(false);
        // Background refreshes must not take the index lock away from the user's own git commands.
        start.ArgumentList.Add("--no-optional-locks");
        // File names such as [x].cs must not be read as glob patterns. check-ignore takes its paths
        // as they are, and refuses the option.
        if (arguments is not ["check-ignore", ..])
            start.ArgumentList.Add("--literal-pathspecs");
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return null;

            try
            {
                // The process's own reader switches encoding when the output starts with a byte order
                // mark, which would garble a file that is being read byte for byte.
                using var reader = new StreamReader(process.StandardOutput.BaseStream, outputEncoding,
                    detectEncodingFromByteOrderMarks: false);
                var output = reader.ReadToEndAsync(token);
                var errors = process.StandardError.ReadToEndAsync(token);
                if (input is not null)
                {
                    await process.StandardInput.WriteAsync(input.AsMemory(), token);
                    process.StandardInput.Close();
                }
                await process.WaitForExitAsync(token);
                return new GitResult(process.ExitCode, await output, await errors);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                }
                throw;
            }
        }
        catch (Exception error) when (error is Win32Exception or IOException)
        {
            return null;
        }
    }
}
