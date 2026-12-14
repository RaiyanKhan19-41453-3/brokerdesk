using System.Diagnostics;
using System.Security.Cryptography;

namespace BrokerDesk.IntegrationTests;

/// <summary>
/// Round-22 failure-injection tests for scripts/prod-backup.sh and scripts/prod-restore-verify.sh.
/// Executed against fake docker/stub commands in disposable temp directories — never touches real
/// volumes, databases, or user backups. Asserts filesystem outcomes (no partial final set,
/// staging cleanup, older sets untouched), not script source text.
/// </summary>
public class BackupScriptTests
{
    private const string FixedTs = "20261214T010101Z";

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "bd-backup-" + Guid.NewGuid().ToString("N"));
        public string FakeBin => Path.Combine(Root, "fakebin");
        public string Backups => Path.Combine(Root, "backups");
        public string Work => Path.Combine(Root, "work");
        public string Log => Path.Combine(Root, "docker.log");
        public string RepoRoot { get; }

        public Fixture()
        {
            RepoRoot = FindRepoRoot();
            Directory.CreateDirectory(FakeBin);
            Directory.CreateDirectory(Backups);
            Directory.CreateDirectory(Work);
            WriteExec(Path.Combine(FakeBin, "docker"), FakeDocker);
            WriteExec(Path.Combine(FakeBin, "df"), """
                #!/usr/bin/env bash
                if [ "${FAKE_FAIL_STAGE:-}" = "diskspace" ]; then
                  printf 'Filesystem 1024-blocks Used Available Capacity Mounted on\n/dev/fake 1000000 999999 1 100%% /\n'
                  exit 0
                fi
                exec /bin/df "$@"
                """);
            WriteExec(Path.Combine(FakeBin, "sha256sum"), """
                #!/usr/bin/env bash
                if [ "${FAKE_FAIL_STAGE:-}" = "manifest" ]; then echo "fake sha256sum failure" >&2; exit 1; fi
                if [ -n "${FAKE_PAUSE_AT_MANIFEST:-}" ]; then
                  c=0; [ -f "$FAKE_COUNTER" ] && c=$(cat "$FAKE_COUNTER")
                  c=$((c+1)); echo "$c" > "$FAKE_COUNTER"
                  if [ "$c" -ge 3 ]; then
                    touch "$FAKE_READY"
                    for i in $(seq 1 600); do [ -f "$FAKE_GO" ] && break; sleep 0.05; done
                  fi
                fi
                exec /bin/sha256sum "$@"
                """);
            WriteExec(Path.Combine(FakeBin, "perl"), """
                #!/usr/bin/env bash
                if [ "${FAKE_FAIL_STAGE:-}" = "publish" ]; then echo "fake publish failure" >&2; exit 1; fi
                exec /usr/bin/perl "$@"
                """);
            WriteExec(Path.Combine(FakeBin, "mv"), """
                #!/usr/bin/env bash
                if [ "${FAKE_FAIL_STAGE:-}" = "publish" ]; then
                  case "$*" in *".staging-"*) echo "fake publish rename failure" >&2; exit 1;; esac
                fi
                exec /bin/mv "$@"
                """);
            WriteExec(Path.Combine(FakeBin, "date"), """
                #!/usr/bin/env bash
                case "$*" in *"%Y%m%dT%H%M%SZ"*) echo "${FAKE_FIXED_TS:-20261214T010101Z}";; *) exec /bin/date "$@";; esac
                """);
        }

        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (var i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "scripts", "prod-backup.sh")))
                    return dir.FullName;
            }
            throw new InvalidOperationException("repo root not found from " + AppContext.BaseDirectory);
        }

        private static void WriteExec(string path, string content)
        {
            File.WriteAllText(path, content + "\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        public (Process Proc, Task<string> Output) StartRun(string scriptRel, string failStage = "",
            Dictionary<string, string?>? envExtra = null, string? arg = null)
        {
            var psi = new ProcessStartInfo("bash", $"\"{Path.Combine(RepoRoot, scriptRel)}\"" + (arg is null ? "" : $" \"{arg}\""))
            {
                WorkingDirectory = Work,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            var env = psi.Environment;
            env["PATH"] = FakeBin + ":" + (env.TryGetValue("PATH", out var existingPath) ? existingPath : "/usr/bin:/bin");
            env["BACKUP_DIR"] = Backups;
            env["COMPOSE_PROJECT_NAME"] = "testproj";
            env["COMPOSE_FILE"] = "docker-compose.prod.yml";
            env["POSTGRES_DB"] = "testdb";
            env["POSTGRES_USER"] = "testuser";
            env["FAKE_FAIL_STAGE"] = failStage;
            env["FAKE_FIXED_TS"] = FixedTs;
            env["FAKE_DOCKER_LOG"] = Log;
            if (envExtra is not null)
            {
                foreach (var (k, v) in envExtra)
                {
                    if (v is null) env.Remove(k); else env[k] = v;
                }
            }
            var proc = Process.Start(psi)!;
            var output = Task.WhenAll(proc.StandardOutput.ReadToEndAsync(), proc.StandardError.ReadToEndAsync())
                .ContinueWith(t => string.Concat(t.Result));
            return (proc, output);
        }

        public async Task<(int Exit, string Output)> RunAsync(string scriptRel, string failStage = "",
            Dictionary<string, string?>? envExtra = null, string? arg = null)
        {
            var (proc, outputTask) = StartRun(scriptRel, failStage, envExtra, arg);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try { await proc.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException) { proc.Kill(true); throw; }
            var output = await outputTask;
            var exitCode = proc.ExitCode;
            proc.Dispose();
            return (exitCode, output);
        }

        public List<DirectoryInfo> FinalSets() => new DirectoryInfo(Backups).GetDirectories("brokerdesk-*")
            .Where(d => !d.Name.StartsWith('.')).ToList();

        public List<string> StagingLeftovers() => Directory.Exists(Backups)
            ? Directory.GetFileSystemEntries(Backups).Where(e => Path.GetFileName(e).StartsWith(".staging-")).ToList()
            : [];

        public void Dispose()
        {
            try { Directory.Delete(Root, true); } catch { /* best effort */ }
        }
    }

    private const string FakeDocker = """
        #!/usr/bin/env bash
        echo "docker $*" >> "${FAKE_DOCKER_LOG:-/dev/null}"
        if [ "${1:-}" = "volume" ]; then exit 0; fi
        if [ "${1:-}" = "compose" ]; then
          args="$*"
          case "$args" in
            *"pg_restore --list"*)
              cat >/dev/null
              if [ "${FAKE_FAIL_STAGE:-}" = "dump_validate" ]; then echo "fake dump validation failure" >&2; exit 1; fi
              exit 0;;
            *pg_restore*)
              cat >/dev/null
              [ -n "${FAKE_RESTORE_FAIL_PG:-}" ] && exit 1
              exit 0;;
            *pg_dump*)
              if [ "${FAKE_FAIL_STAGE:-}" = "dump_create" ]; then echo "fake pg_dump failure" >&2; exit 1; fi
              if [ "${FAKE_FAIL_STAGE:-}" = "dump_create_empty" ]; then exit 0; fi
              printf 'FAKE-PGDUMP-CONTENT\n'; exit 0;;
            *psql*)
              case "$args" in
                *__EFMigrationsHistory*) echo 9;;
                *information_schema*) echo 35;;
                *Tenants*) echo 2;;
                *) echo "";;
              esac
              exit 0;;
          esac
          exit 0
        fi
        if [ "${1:-}" = "run" ]; then
          hostdir=""; target=""; mode=""; prev=""
          for a in "$@"; do
            case "$a" in *:/backups|*:/backups:ro|*:/staging|*:/staging:ro) hostdir="${a%%:*}";; esac
            if [ "$prev" = "czf" ] || [ "$prev" = "tzf" ]; then target="$a"; mode="$prev"; fi
            prev="$a"
          done
          rel="${target#/staging/}"; rel="${rel#/backups/}"; file="$hostdir/$rel"
          case "$target" in
            *documents*) s_create=docs_create; s_validate=docs_validate;;
            *dataprotection*) s_create=dp_create; s_validate=dp_validate;;
            *) s_create="__never__"; s_validate="__never2__";;
          esac
          if [ "$mode" = "czf" ]; then
            if [ "${FAKE_FAIL_STAGE:-}" = "$s_create" ]; then echo "fake tar create failure" >&2; exit 1; fi
            stage="$(mktemp -d)"
            case "$target" in
              *documents*) printf '%s\n' "${FAKE_PROBE_TEXT:-probe-document-content}" > "$stage/probe.txt";;
              *dataprotection*) printf '<key id="fake" version="1" />\n' > "$stage/key-1.xml";;
              *) printf 'x\n' > "$stage/file.txt";;
            esac
            tar czf "$file" -C "$stage" .
            rc=$?; rm -rf "$stage"; exit $rc
          fi
          if [ "$mode" = "tzf" ]; then
            if [ "${FAKE_FAIL_STAGE:-}" = "$s_validate" ]; then exit 1; fi
            [ -s "$file" ] || exit 1
            tar tzf "$file" >/dev/null; exit $?
          fi
        fi
        exit 0
        """;

    private static void AssertManifestMatches(DirectoryInfo setDir)
    {
        var manifest = setDir.GetFiles("*.manifest.txt").Single();
        var lines = File.ReadAllLines(manifest.FullName)
            .Where(l => System.Text.RegularExpressions.Regex.IsMatch(l, "^[0-9a-f]{64}"))
            .ToList();
        Assert.Equal(3, lines.Count);
        foreach (var line in lines)
        {
            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            var file = new FileInfo(Path.Combine(setDir.FullName, parts[1]));
            Assert.True(file.Exists, $"manifest artifact missing: {parts[1]}");
            var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file.FullName))).ToLowerInvariant();
            Assert.Equal(parts[0], sha);
            Assert.Equal(long.Parse(parts[2]), file.Length);
        }
    }

    [Fact]
    public async Task ValidBackup_PublishesCompleteSetAtomically()
    {
        using var fx = new Fixture();
        var (exit, output) = await fx.RunAsync("scripts/prod-backup.sh");
        Assert.Equal(0, exit);
        var set = Assert.Single(fx.FinalSets());
        Assert.Equal($"brokerdesk-{FixedTs}", set.Name);
        Assert.Equal(4, set.GetFiles().Length);
        AssertManifestMatches(set);
        Assert.Empty(fx.StagingLeftovers());
        Assert.Contains("Backup complete", output);
    }

    private async Task AssertStageFailureAsync(string stage, string expectedText)
    {
        using var fx = new Fixture();
        // Pre-existing older valid set must never be touched.
        var oldSet = Directory.CreateDirectory(Path.Combine(fx.Backups, "brokerdesk-20000101T000000Z"));
        var sentinel = Path.Combine(oldSet.FullName, "sentinel.txt");
        await File.WriteAllTextAsync(sentinel, "old-backup");
        var (exit, output) = await fx.RunAsync("scripts/prod-backup.sh", failStage: stage);
        Assert.NotEqual(0, exit);
        Assert.Contains(expectedText, output);
        // No NEW final set visible; only the pre-existing one remains, unchanged.
        Assert.Single(fx.FinalSets());
        Assert.Equal("old-backup", await File.ReadAllTextAsync(sentinel));
        Assert.Empty(fx.StagingLeftovers());
    }

    [Fact] public Task DumpCreateFailure_NoFinalSet() => AssertStageFailureAsync("dump_create", "[pg_dump]");
    [Fact] public Task DumpEmptyOutput_Rejected() => AssertStageFailureAsync("dump_create_empty", "[pg_dump]");
    [Fact] public Task DumpValidateFailure_NoFinalSet() => AssertStageFailureAsync("dump_validate", "[pg_dump_validate]");
    [Fact] public Task DocsCreateFailure_NoFinalSet() => AssertStageFailureAsync("docs_create", "[documents_archive]");
    [Fact] public Task DocsValidateFailure_NoFinalSet() => AssertStageFailureAsync("docs_validate", "[documents_validate]");
    [Fact] public Task DpCreateFailure_NoFinalSet() => AssertStageFailureAsync("dp_create", "[dataprotection_archive]");
    [Fact] public Task DpValidateFailure_NoFinalSet() => AssertStageFailureAsync("dp_validate", "[dataprotection_validate]");
    [Fact] public Task ManifestFailure_NoFinalSet() => AssertStageFailureAsync("manifest", "[manifest]");
    [Fact] public Task PublishFailure_NoFinalSet() => AssertStageFailureAsync("publish", "[publish]");
    [Fact] public Task DiskSpaceFailure_NoFinalSet() => AssertStageFailureAsync("diskspace", "[disk-space]");

    [Fact]
    public async Task Collision_ExistingSetUntouched_SuffixedSetPublished()
    {
        using var fx = new Fixture();
        var existing = Directory.CreateDirectory(Path.Combine(fx.Backups, $"brokerdesk-{FixedTs}"));
        var sentinel = Path.Combine(existing.FullName, "sentinel.txt");
        await File.WriteAllTextAsync(sentinel, "do-not-overwrite");
        var (exit, _) = await fx.RunAsync("scripts/prod-backup.sh");
        Assert.Equal(0, exit);
        Assert.Equal("do-not-overwrite", await File.ReadAllTextAsync(sentinel));
        Assert.Equal(2, fx.FinalSets().Count);
        var published = fx.FinalSets().Single(d => d.Name == $"brokerdesk-{FixedTs}-2");
        AssertManifestMatches(published);
        Assert.Empty(fx.StagingLeftovers());
    }

    [Fact]
    public async Task MalformedEnvFile_FailsClearly_NoFinalSet()
    {
        using var fx = new Fixture();
        await File.WriteAllTextAsync(Path.Combine(fx.Work, ".env"), "{{{ not valid shell");
        var (exit, output) = await fx.RunAsync("scripts/prod-backup.sh");
        Assert.NotEqual(0, exit);
        Assert.Contains(".env", output);
        Assert.Empty(fx.FinalSets());
        Assert.Empty(fx.StagingLeftovers());
    }

    [Fact]
    public async Task MissingRequiredEnv_FailsClearly()
    {
        using var fx = new Fixture();
        var (exit, output) = await fx.RunAsync("scripts/prod-backup.sh", envExtra: new()
        {
            ["POSTGRES_DB"] = null, ["POSTGRES_USER"] = null
        });
        Assert.NotEqual(0, exit);
        Assert.Contains("POSTGRES_DB", output);
        Assert.Empty(fx.FinalSets());
    }

    [Fact]
    public async Task EnvPrecedence_ExternalWinsOverDotEnv()
    {
        using var fx = new Fixture();
        await File.WriteAllTextAsync(Path.Combine(fx.Work, ".env"), "POSTGRES_DB=dotenvdb\nPOSTGRES_USER=dotenvuser\n");
        var (exit, _) = await fx.RunAsync("scripts/prod-backup.sh", envExtra: new() { ["POSTGRES_DB"] = "externaldb" });
        Assert.Equal(0, exit);
        var log = await File.ReadAllTextAsync(fx.Log);
        Assert.Contains("pg_dump -U testuser -d externaldb", log);
        Assert.DoesNotContain("-d dotenvdb", log);
    }

    private async Task<(Fixture Fx, DirectoryInfo Set)> MakeValidSetAsync()
    {
        var fx = new Fixture();
        var (exit, output) = await fx.RunAsync("scripts/prod-backup.sh");
        Assert.Equal(0, exit);
        return (fx, Assert.Single(fx.FinalSets()));
    }

    [Fact]
    public async Task RestoreVerify_ValidSet_SucceedsAndCleansUp()
    {
        var (fx, set) = await MakeValidSetAsync();
        using var _fx = fx;
        var (exit, output) = await fx.RunAsync("scripts/prod-restore-verify.sh", arg: set.FullName);
        Assert.Equal(0, exit);
        Assert.Contains("RESTORE VERIFIED", output);
        Assert.Contains("Documents restored: 1 file(s)", output);
        Assert.Contains("DataProtection keys restored: 1 key file(s)", output);
        var log = await File.ReadAllTextAsync(fx.Log);
        Assert.Contains("DROP DATABASE", log); // throwaway DB cleanup executed
    }

    private static DirectoryInfo CloneSet(Fixture fx, DirectoryInfo set)
    {
        var copy = Directory.CreateDirectory(Path.Combine(fx.Root, "clone-" + Guid.NewGuid().ToString("N")[..8], set.Name));
        foreach (var f in set.GetFiles()) f.CopyTo(Path.Combine(copy.FullName, f.Name));
        return copy;
    }

    [Fact]
    public async Task RestoreVerify_MissingArtifact_Fails()
    {
        var (fx, set) = await MakeValidSetAsync();
        using var _fx = fx;
        var clone = CloneSet(fx, set);
        File.Delete(Path.Combine(clone.FullName, clone.GetFiles("dataprotection-*.tgz").Single().Name));
        var (exit, output) = await fx.RunAsync("scripts/prod-restore-verify.sh", arg: clone.FullName);
        Assert.NotEqual(0, exit);
        Assert.Contains("missing", output);
    }

    [Fact]
    public async Task RestoreVerify_CorruptedArtifact_Fails()
    {
        var (fx, set) = await MakeValidSetAsync();
        using var _fx = fx;
        var clone = CloneSet(fx, set);
        await File.WriteAllTextAsync(Path.Combine(clone.FullName, clone.GetFiles("documents-*.tgz").Single().Name), "garbage-not-tar");
        var (exit, output) = await fx.RunAsync("scripts/prod-restore-verify.sh", arg: clone.FullName);
        Assert.NotEqual(0, exit);
        Assert.True(output.Contains("checksum mismatch") || output.Contains("integrity"), output);
    }

    [Fact]
    public async Task RestoreVerify_TamperedArtifactChecksumMismatch_Fails()
    {
        var (fx, set) = await MakeValidSetAsync();
        using var _fx = fx;
        var clone = CloneSet(fx, set);
        var dump = Path.Combine(clone.FullName, clone.GetFiles("*.dump").Single().Name);
        await File.AppendAllTextAsync(dump, "tamper");
        var (exit, output) = await fx.RunAsync("scripts/prod-restore-verify.sh", arg: clone.FullName);
        Assert.NotEqual(0, exit);
        Assert.Contains("checksum mismatch", output);
    }

    [Fact]
    public async Task RestoreVerify_ModifiedManifest_Fails()
    {
        var (fx, set) = await MakeValidSetAsync();
        using var _fx = fx;
        var clone = CloneSet(fx, set);
        var manifest = clone.GetFiles("*.manifest.txt").Single();
        var text = await File.ReadAllTextAsync(manifest.FullName);
        var tampered = new System.Text.RegularExpressions.Regex("^[0-9a-f]{64}", System.Text.RegularExpressions.RegexOptions.Multiline).Replace(text, "0000000000000000000000000000000000000000000000000000000000000000", 1);
        await File.WriteAllTextAsync(manifest.FullName, tampered);
        var (exit, output) = await fx.RunAsync("scripts/prod-restore-verify.sh", arg: clone.FullName);
        Assert.NotEqual(0, exit);
        Assert.Contains("checksum mismatch", output);
    }

    [Fact]
    public async Task RestoreVerify_MismatchedSetFiles_Fail()
    {
        var (fx, set) = await MakeValidSetAsync();
        using var _fx = fx;
        // A second valid set with a different fixed timestamp supplies a foreign documents archive.
        var (exit2, _) = await fx.RunAsync("scripts/prod-backup.sh", envExtra: new() { ["FAKE_FIXED_TS"] = "20261215T020202Z", ["FAKE_PROBE_TEXT"] = "foreign-probe-content" });
        Assert.Equal(0, exit2);
        var other = fx.FinalSets().Single(d => d.Name.Contains("20261215"));
        var clone = CloneSet(fx, set);
        var foreign = other.GetFiles("documents-*.tgz").Single();
        File.Copy(foreign.FullName, Path.Combine(clone.FullName, clone.GetFiles("documents-*.tgz").Single().Name), overwrite: true);
        var (exit, output) = await fx.RunAsync("scripts/prod-restore-verify.sh", arg: clone.FullName);
        Assert.NotEqual(0, exit);
        Assert.True(output.Contains("checksum mismatch") || output.Contains("size mismatch"), output);
    }

    [Fact]
    public async Task RestoreVerify_MalformedManifest_Fails()
    {
        var (fx, set) = await MakeValidSetAsync();
        using var _fx = fx;
        var clone = CloneSet(fx, set);
        await File.WriteAllTextAsync(clone.GetFiles("*.manifest.txt").Single().FullName, "this is not a manifest" + Environment.NewLine);
        var (exit, output) = await fx.RunAsync("scripts/prod-restore-verify.sh", arg: clone.FullName);
        Assert.NotEqual(0, exit);
        Assert.Contains("manifest", output);
    }

    [Fact]
    public async Task RestoreVerify_UnexpectedFile_Rejected()
    {
        var (fx, set) = await MakeValidSetAsync();
        using var _fx = fx;
        var clone = CloneSet(fx, set);
        await File.WriteAllTextAsync(Path.Combine(clone.FullName, "unexpected.txt"), "x");
        var (exit, output) = await fx.RunAsync("scripts/prod-restore-verify.sh", arg: clone.FullName);
        Assert.NotEqual(0, exit);
        Assert.Contains("unexpected", output);
    }

    [Fact]
    public async Task PublishRace_CompetitorCreatesDestinationFirst_BackupFailsSafely()
    {
        using var fx = new Fixture();
        var counter = Path.Combine(fx.Root, "counter"); var ready = Path.Combine(fx.Root, "ready"); var go = Path.Combine(fx.Root, "go");
        var (proc, outputTask) = fx.StartRun("scripts/prod-backup.sh", envExtra: new()
        {
            ["FAKE_PAUSE_AT_MANIFEST"] = "1", ["FAKE_COUNTER"] = counter, ["FAKE_READY"] = ready, ["FAKE_GO"] = go
        });
        // Deterministic sync: the backup is paused inside manifest generation (after staging +
        // validation, before publication). Create the intended destination competing-side now.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!File.Exists(ready) && DateTime.UtcNow < deadline) await Task.Delay(25);
        Assert.True(File.Exists(ready), "backup never reached the pre-publication pause point");
        var competitor = Directory.CreateDirectory(Path.Combine(fx.Backups, $"brokerdesk-{FixedTs}"));
        var sentinel = Path.Combine(competitor.FullName, "sentinel.txt");
        await File.WriteAllTextAsync(sentinel, "competitor-do-not-touch");
        await File.WriteAllTextAsync(go, "go");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await proc.WaitForExitAsync(cts.Token);
        var output = await outputTask;
        Assert.NotEqual(0, proc.ExitCode);
        Assert.Contains("[publish]", output);
        // Competing directory untouched: only the sentinel, no nested staging/backup inside it.
        Assert.Equal("sentinel.txt", Assert.Single(competitor.GetFiles()).Name);
        Assert.Equal("competitor-do-not-touch", await File.ReadAllTextAsync(sentinel));
        Assert.Empty(fx.StagingLeftovers());
        Assert.Single(fx.FinalSets()); // only the competitor's own directory
        proc.Dispose();
    }

    [Fact]
    public async Task ConcurrentBackups_SameTimestamp_ExactlyOnePublishes()
    {
        using var fx = new Fixture();
        (Process Proc, Task<string> Output) Start(string id)
        {
            var counter = Path.Combine(fx.Root, $"counter-{id}"); var ready = Path.Combine(fx.Root, $"ready-{id}"); var go = Path.Combine(fx.Root, $"go-{id}");
            return fx.StartRun("scripts/prod-backup.sh", envExtra: new()
            {
                ["FAKE_PAUSE_AT_MANIFEST"] = "1", ["FAKE_COUNTER"] = counter, ["FAKE_READY"] = ready, ["FAKE_GO"] = go
            });
        }
        var a = Start("a"); var b = Start("b");
        // Both must be parked pre-publication before either is released (deterministic race window).
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(Path.Combine(fx.Root, "ready-a")) && File.Exists(Path.Combine(fx.Root, "ready-b"))) break;
            await Task.Delay(25);
        }
        Assert.True(File.Exists(Path.Combine(fx.Root, "ready-a")), "first backup never paused");
        Assert.True(File.Exists(Path.Combine(fx.Root, "ready-b")), "second backup never paused");
        await File.WriteAllTextAsync(Path.Combine(fx.Root, "go-a"), "go");
        await File.WriteAllTextAsync(Path.Combine(fx.Root, "go-b"), "go");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await a.Proc.WaitForExitAsync(cts.Token);
        await b.Proc.WaitForExitAsync(cts.Token);
        var exits = new[] { a.Proc.ExitCode, b.Proc.ExitCode };
        Assert.Equal(1, exits.Count(e => e == 0));
        Assert.Equal(1, exits.Count(e => e != 0));
        var set = Assert.Single(fx.FinalSets());
        Assert.Equal($"brokerdesk-{FixedTs}", set.Name);
        AssertManifestMatches(set);
        Assert.Empty(fx.StagingLeftovers());
        a.Proc.Dispose(); b.Proc.Dispose();
    }
}
