// File: LoopDriverFailureSignatureTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// H-82 (job-37, 2026-12-05): a Parsely brief asked for mutation checks - break the code on
// purpose, run `dotnet build -v q; dotnet test`, confirm the test fails, restore. Three DIFFERENT
// deliberate mutations failed three DIFFERENT tests in different assemblies, and the thrash guard
// injected "STOP. The SAME failure has now occurred 3 times in a row:\n0 Error(s)" - the research
// nudge fired at 3. job-37 itself was nudged once and completed; it was NOT killed. The risk is
// prospective: the guard stops the job at 5 (ThrashAbortThreshold) once the nudge is spent, and
// briefs routinely have 4+ mutation checks in a row, so a correct job could reach that.
//
// Cause: LoopDriver.NormalizeFailureSignature took the first output line containing "error"
// (case-insensitive). A build+test run in one shell command prints the SUCCESSFUL build's summary
// - "    0 Error(s)" - ahead of the test failures, so that line was the signature of every run,
// whatever test actually failed. The signature now identifies the failure instead of the tool
// output around it: failing test names when the output is a test run with failures, else the first
// real (non-zero-count) error line, else the first line as before.
//
// Field-shape correction (independent review, S1): the three outputs job-37 actually ran are
// saved verbatim below (Job37Run1/2/3, copied byte-for-byte from the captured console text,
// including the console-wrapped failure lines). They are xUnit v2 through VSTest: each failure is
// a line like "[xUnit.net 00:00:01.72]     Ns.Cls.Method(args...) [FAIL]", with the long name
// wrapped onto the next line before " [FAIL]". There is NO "  Failed Name [12 ms]" line anywhere -
// that is the classic VSTest console-logger shape, which is what the first pass of this fix was
// tested against (a fixture that claimed to be "what job-37 actually ran" but was not). Rule (a)
// of the signature did not fire on the real output at all, so the field case was not fixed: the
// three runs signed as "Build succeeded." / "Build succeeded." / "Error Message:" and runs 1 and
// 2 - which failed DIFFERENT tests - collided. TestRunOutcome.Parse now recognises the xUnit v2
// shape (RepeatedTestFailures.cs), and the verbatim outputs below pin the end-to-end behaviour.
//
// The unit tests below pin each branch of the rule; the loop tests pin what the brief actually
// cares about - three different failing tests do not trip the guard, and the same failing test
// three times still does.

using System.Text;
using Xunit;
using static DevMind.Core.Tests.LoopDriverTest;

namespace DevMind.Core.Tests
{
    public sealed class LoopDriverFailureSignatureTests
    {
        // ── The verbatim job-37 outputs ─────────────────────────────────────────────────
        // Copied exactly from the captured console text of the three `dotnet build -v q;
        // dotnet test` runs job-37 executed (CRLF line endings and all, including the trailing
        // space on the wrapped argument lines). These are the shapes the guard actually saw.

        /// <summary>Run 1: two assemblies, one failing theory each - the SAME method name in two
        /// different namespaces, on a wrapped line whose " [FAIL]" lands on the next line.</summary>
        private const string Job37Run1 =
            "\r\n" +
            "Build succeeded.\r\n" +
            "    0 Warning(s)\r\n" +
            "    0 Error(s)\r\n" +
            "\r\n" +
            "Time Elapsed 00:00:03.09\r\n" +
            "\r\n" +
            "Build succeeded.\r\n" +
            "    0 Warning(s)\r\n" +
            "    0 Error(s)\r\n" +
            "\r\n" +
            "Time Elapsed 00:00:03.69\r\n" +
            "\r\n" +
            "[xUnit.net 00:00:01.72]     Parsely.Processing.Tests.Pipeline.LocalDbAvailabilityTests.SkipsAreTolerated_DecidesEveryCombinationOfAvailabilityAndOptOut(localDbAvailable: False, allowNoLocalDb: null, \r\n" +
            "expected: False) [FAIL]\r\n" +
            "   Assert.Equal() Failure: Values differ\r\n" +
            "Failed!  - Failed:     1, Passed:     4, Skipped:     0, Total:     5, Duration: 10 ms - Parsely.Processing.Tests.dll (net10.0)\r\n" +
            "[xUnit.net 00:00:00.36]     Parsely.Api.Tests.Services.LocalDbAvailabilityTests.SkipsAreTolerated_DecidesEveryCombinationOfAvailabilityAndOptOut(localDbAvailable: False, allowNoLocalDb: null, \r\n" +
            "expected: False) [FAIL]\r\n" +
            "   Assert.Equal() Failure: Values differ\r\n" +
            "Failed!  - Failed:     1, Passed:     4, Skipped:     0, Total:     5, Duration: 7 ms - Parsely.Api.Tests.dll (net10.0)\r\n";

        /// <summary>Run 2: two different methods in one assembly, unwrapped " [FAIL]" lines.</summary>
        private const string Job37Run2 =
            "\r\n" +
            "Build succeeded.\r\n" +
            "    0 Warning(s)\r\n" +
            "    0 Error(s)\r\n" +
            "\r\n" +
            "Time Elapsed 00:00:04.22\r\n" +
            "\r\n" +
            "[xUnit.net 00:00:03.10]     Parsely.Api.Tests.Services.MU5SystemLockTests.ReleaseSystemAsync_Idempotent [FAIL]\r\n" +
            "[xUnit.net 00:00:03.11]     Parsely.Api.Tests.Services.MU2LockTests.ReleaseAsync_Idempotent_AlreadyUnlocked [FAIL]\r\n" +
            "Failed!  - Failed:     2, Passed:     0, Skipped:     0, Total:     2, Duration: 1 s - Parsely.Api.Tests.dll (net10.0)\r\n";

        /// <summary>Run 3: one failing method, with an "  Error Message:" detail line - the line
        /// the OLD rule (b) fell through to once rule (a) failed to fire.</summary>
        private const string Job37Run3 =
            "\r\n" +
            "Build succeeded.\r\n" +
            "    0 Warning(s)\r\n" +
            "    0 Error(s)\r\n" +
            "\r\n" +
            "Time Elapsed 00:00:01.22\r\n" +
            "\r\n" +
            "[xUnit.net 00:00:00.29]     Parsely.ScanAgent.Tests.ScannerTests.NTwainScannerSource_AfterDispose_ScanThrowsObjectDisposed [FAIL]\r\n" +
            "  Error Message:\r\n" +
            "Expected: typeof(System.ObjectDisposedException)\r\n" +
            "Failed!  - Failed:     1, Passed:     0, Skipped:     0, Total:     1, Duration: 139 ms - Parsely.ScanAgent.Tests.dll (net10.0)\r\n";

        /// <summary>The failing method names behind the verbatim outputs, in the order the
        /// parser's sorted set produces them. Run 1's two names join to 241 characters, so its
        /// signature is the join truncated to the 240-char cap - asserted explicitly below.</summary>
        private const string Run1NameA =
            "Parsely.Api.Tests.Services.LocalDbAvailabilityTests.SkipsAreTolerated_DecidesEveryCombinationOfAvailabilityAndOptOut";
        private const string Run1NameB =
            "Parsely.Processing.Tests.Pipeline.LocalDbAvailabilityTests.SkipsAreTolerated_DecidesEveryCombinationOfAvailabilityAndOptOut";
        private const string Run2NameA = "Parsely.Api.Tests.Services.MU2LockTests.ReleaseAsync_Idempotent_AlreadyUnlocked";
        private const string Run2NameB = "Parsely.Api.Tests.Services.MU5SystemLockTests.ReleaseSystemAsync_Idempotent";
        private const string Run3Name =
            "Parsely.ScanAgent.Tests.ScannerTests.NTwainScannerSource_AfterDispose_ScanThrowsObjectDisposed";

        // ── Classic VSTest console-logger fixture ───────────────────────────────────────
        // NOT what job-37 ran (see the header): this is the "  Failed Name [12 ms]" shape the
        // H-58 parser has always recognised, kept as a fixture for the rule-(a) branch and the
        // loop tests. It is labelled as such so no test again claims the field produced it.

        /// <summary>A successful <c>dotnet build</c> (whose summary ends in "    0 Error(s)")
        /// followed in the SAME output by a classic-VSTest <c>dotnet test</c> that fails
        /// <paramref name="failingTest"/>. <paramref name="passed"/> varies the surrounding text
        /// without changing the failure, so a test can tell "the signature is the failing test"
        /// apart from "the signature is whatever the build printed".</summary>
        private static string BuildThenTest(string failingTest, int passed = 40, string duration = "12 ms")
            => "  Determining projects to restore...\n" +
               "  All projects are up-to-date for restore.\n" +
               "  DevMind.Core -> C:\\src\\repo\\DevMind.Core\\bin\\Debug\\net10.0\\DevMind.Core.dll\n" +
               "  DevMind.Core.Tests -> C:\\src\\repo\\DevMind.Core.Tests\\bin\\Debug\\net10.0\\DevMind.Core.Tests.dll\n" +
               "\n" +
               "Build succeeded.\n" +
               "\n" +
               "       0 Warning(s)\n" +
               "       0 Error(s)\n" +
               "\n" +
               " Time Elapsed 00:00:03.21\n" +
               "\n" +
               "Test run for C:\\src\\repo\\DevMind.Core.Tests\\bin\\Debug\\net10.0\\DevMind.Core.Tests.dll (net10.0)\n" +
               "  Failed " + failingTest + " [" + duration + "]\n" +
               "  Error Message:\n" +
               "   Assert.True() Failure\n" +
               "  Failed!  - Failed:     1, Passed: " + passed.ToString().PadLeft(4) +
               ", Skipped:     0, Total:    41, Duration: 2 s - DevMind.Core.Tests.dll (net10.0)\n";

        /// <summary>A failed build: MSBuild diagnostics, the "Build FAILED." banner and a
        /// non-zero count line — the shape rule (b) reads.</summary>
        private static string BuildFailed(params string[] diagnostics)
        {
            var sb = new StringBuilder();
            sb.Append("  Determining projects to restore...\n");
            foreach (string d in diagnostics) sb.Append(d).Append('\n');
            sb.Append("\nBuild FAILED.\n\n       ").Append(diagnostics.Length).Append(" Error(s)\n");
            return sb.ToString();
        }

        private static ToolCallResult FailingShell(string command)
            => Tool("run_shell", "{\"command\":\"" + command + "\"}");

        // ── The verbatim job-37 case, end to end ────────────────────────────────────────

        // The field case that S1 showed was NOT fixed by the first pass: the three real outputs
        // must now give three different signatures, each the failing test name(s). Under the old
        // rule all three signed as build-summary noise ("Build succeeded." / "Build succeeded." /
        // "Error Message:") and runs 1 and 2 - different tests - collided.
        [Fact]
        public void Job37Verbatim_ThreeRuns_GiveThreeDifferentSignatures_EachNamingTheFailingTests()
        {
            string sig1 = LoopDriver.NormalizeFailureSignature(Job37Run1);
            string sig2 = LoopDriver.NormalizeFailureSignature(Job37Run2);
            string sig3 = LoopDriver.NormalizeFailureSignature(Job37Run3);

            Assert.Equal(3, new[] { sig1, sig2, sig3 }.Distinct(StringComparer.Ordinal).Count());
            Assert.NotEqual(sig1, sig2);   // the specific collision S1 found

            // Each signature IS the failing test name(s) - nothing from the build summary.
            // Run 1's join is 241 chars, so its signature is the join truncated to the 240 cap.
            string run1Join = Run1NameA + ", " + Run1NameB;
            Assert.Equal(241, run1Join.Length);
            Assert.Equal(run1Join.Substring(0, 240), sig1);
            Assert.Equal(240, sig1.Length);
            Assert.Equal(Run2NameA + ", " + Run2NameB, sig2);
            Assert.Equal(Run3Name, sig3);

            Assert.All(new[] { sig1, sig2, sig3 }, s =>
                Assert.DoesNotContain("0 Error(s)", s, StringComparison.Ordinal));
            Assert.All(new[] { sig1, sig2, sig3 }, s =>
                Assert.DoesNotContain("Build succeeded", s, StringComparison.Ordinal));
            Assert.All(new[] { sig1, sig2, sig3 }, s =>
                Assert.DoesNotContain("Error Message", s, StringComparison.Ordinal));
        }

        // The same xUnit v2 failure twice - different elapsed times, different theory argument
        // rows - must give identical signatures: the identity is the method name, not the data row.
        [Fact]
        public void Job37Verbatim_SameXUnitV2FailureTwice_DifferentElapsedTimeAndTheoryArgs_SameSignature()
        {
            string first =
                "[xUnit.net 00:00:01.72]     Parsely.Processing.Tests.Pipeline.LocalDbAvailabilityTests.SkipsAreTolerated_DecidesEveryCombinationOfAvailabilityAndOptOut(localDbAvailable: False, allowNoLocalDb: null, \r\n" +
                "expected: False) [FAIL]\r\n" +
                "   Assert.Equal() Failure: Values differ\r\n" +
                "Failed!  - Failed:     1, Passed:     4, Skipped:     0, Total:     5, Duration: 10 ms - Parsely.Processing.Tests.dll (net10.0)\r\n";
            string second =
                "[xUnit.net 00:00:04.55]     Parsely.Processing.Tests.Pipeline.LocalDbAvailabilityTests.SkipsAreTolerated_DecidesEveryCombinationOfAvailabilityAndOptOut(localDbAvailable: True, allowNoLocalDb: true, \r\n" +
                "expected: True) [FAIL]\r\n" +
                "   Assert.Equal() Failure: Values differ\r\n" +
                "Failed!  - Failed:     1, Passed:     4, Skipped:     0, Total:     5, Duration: 33 ms - Parsely.Processing.Tests.dll (net10.0)\r\n";

            string sigFirst = LoopDriver.NormalizeFailureSignature(first);
            string sigSecond = LoopDriver.NormalizeFailureSignature(second);

            Assert.Equal(Run1NameB, sigFirst);
            Assert.Equal(sigFirst, sigSecond);
        }

        // The classic VSTest theory form whose argument list contains spaces: the identity is the
        // method name without the argument list, so the signature stays comparable across rows.
        [Fact]
        public void VSTestTheory_WithSpacesInArgs_IsSignedByMethodName()
        {
            string output =
                "  Failed Parsely.Tests.BuildTests.NoLegacyErrors(line: \"0 Error(s)\") [< 1 ms]\n" +
                "  Error Message:\n" +
                "   Assert.True() Failure\n" +
                "Test Run Failed.\n" +
                "Total tests: 1\n";

            Assert.Equal("Parsely.Tests.BuildTests.NoLegacyErrors",
                LoopDriver.NormalizeFailureSignature(output));
        }

        // ── (a) a test run with failing tests ───────────────────────────────────────────

        // The classic-VSTest shape, end to end: three runs, three different failing tests, three
        // different signatures. Under the old rule all three were "0 Error(s)" and the guard
        // counted them as one repeated failure. (For the shape job-37 ACTUALLY produced, see the
        // verbatim tests above.)
        [Fact]
        public void VSTestForm_ThreeDifferentFailingTests_GiveThreeDifferentSignatures()
        {
            string[] tests =
            {
                "DevMind.Core.Tests.PatchEngineTests.Find_AmbiguousTextIsRejected",
                "DevMind.Core.Tests.LoopDriverTests.ThrashGuard_NudgesAtThree",
                "DevMind.Core.Tests.ShellRunnerTests.JobObject_KillsOnClose",
            };

            var signatures = tests
                .Select(t => LoopDriver.NormalizeFailureSignature(BuildThenTest(t)))
                .ToList();

            Assert.Equal(3, signatures.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(tests, signatures);          // each signature IS its failing test
            Assert.All(signatures, s =>
                Assert.DoesNotContain("0 Error(s)", s, StringComparison.Ordinal));
            Assert.All(signatures, s =>
                Assert.DoesNotContain("Build succeeded", s, StringComparison.Ordinal));
        }

        // Real thrashing must still be caught: the same test failing run after run keeps one
        // signature even when the rest of the output moves (different duration, different pass
        // count, a different assembly's build lines).
        [Fact]
        public void TheSameFailingTest_GivesTheSameSignature_WhenTheSurroundingsMove()
        {
            string first  = LoopDriver.NormalizeFailureSignature(BuildThenTest("Ns.Guard.SameTest"));
            string second = LoopDriver.NormalizeFailureSignature(
                BuildThenTest("Ns.Guard.SameTest", passed: 39, duration: "30 ms"));

            Assert.Equal("Ns.Guard.SameTest", first);
            Assert.Equal(first, second);
        }

        [Fact]
        public void SeveralFailingTestsInOneRun_SignatureIsEveryName_SortedAndJoined()
        {
            // Printed out of order on purpose: the parser's sorted set is what decides.
            string output =
                "  Failed Zeta.Tests.Last [12 ms]\n" +
                "  Error Message:\n   Assert.True() Failure\n" +
                "  Failed Alpha.Tests.First [7 ms]\n" +
                "  Error Message:\n   Assert.Equal() Failure\n" +
                "Test Run Failed.\nTotal tests: 2\n";

            Assert.Equal("Alpha.Tests.First, Zeta.Tests.Last", LoopDriver.NormalizeFailureSignature(output));
        }

        // A failing run that names no test (quiet verbosity) has nothing to sign from rule (a):
        // it falls through to the line rules rather than to an empty signature.
        [Fact]
        public void AFailingRunThatNamesNoTest_FallsThroughToTheLineRules()
        {
            string withError =
                "Test Run Failed.\n" +
                "C:\\src\\repo\\App.cs(4,1): error CS0246: The type or namespace name 'Widget' could not be found\n";
            Assert.Contains("error CS0246",
                LoopDriver.NormalizeFailureSignature(withError), StringComparison.Ordinal);

            // No "error" line anywhere: the unchanged first-line fallback.
            string noError =
                "  Failed to load prune package data from PrunePackageData folder\n" +
                "Test Run Failed.\nTotal tests: 3\n";
            Assert.Equal("Failed to load prune package data from PrunePackageData folder",
                LoopDriver.NormalizeFailureSignature(noError));
        }

        // ── (b) the first real error line ───────────────────────────────────────────────

        // The normaliser keeps the whole line verbatim, file path and line number included —
        // it only collapses whitespace and caps the length. So the SAME diagnostic at the SAME
        // place signs the same, and the same message at a different place signs differently.
        // That is pre-existing behaviour H-82 does not change; it is pinned here so the next
        // reader does not have to rediscover it. (It is also why the real-thrash case below is
        // written with one location: an agent that has not fixed the error gets the same
        // location back, which is what the guard counts.)
        [Fact]
        public void TheSameCompileErrorTwice_GivesTheSameSignature()
        {
            const string Diagnostic =
                "C:\\src\\repo\\DevMind.Core\\Widget.cs(12,5): error CS0103: The name 'x' does not exist in the current context";

            string first  = LoopDriver.NormalizeFailureSignature(BuildFailed(Diagnostic));
            string second = LoopDriver.NormalizeFailureSignature(BuildFailed(Diagnostic));

            Assert.Equal(Diagnostic, first);
            Assert.Equal(first, second);
        }

        [Fact]
        public void ADifferentCompileError_GivesADifferentSignature()
        {
            string cs0103 = LoopDriver.NormalizeFailureSignature(BuildFailed(
                "C:\\src\\repo\\DevMind.Core\\Widget.cs(12,5): error CS0103: The name 'x' does not exist in the current context"));
            string cs1503 = LoopDriver.NormalizeFailureSignature(BuildFailed(
                "C:\\src\\repo\\DevMind.Core\\Widget.cs(12,5): error CS1503: Argument 1: cannot convert 'string' to 'int'"));

            Assert.NotEqual(cs0103, cs1503);
        }

        // The same message at a different file/line is a DIFFERENT signature, because the line
        // is kept whole. Stated explicitly so the choice is on the record, not implied.
        [Fact]
        public void TheSameDiagnosticAtADifferentLocation_IsADifferentSignature()
        {
            string here  = LoopDriver.NormalizeFailureSignature(BuildFailed(
                "C:\\src\\repo\\A.cs(12,5): error CS0103: The name 'x' does not exist in the current context"));
            string there = LoopDriver.NormalizeFailureSignature(BuildFailed(
                "C:\\src\\repo\\B.cs(30,9): error CS0103: The name 'x' does not exist in the current context"));

            Assert.NotEqual(here, there);
        }

        // A count line with no diagnostic behind it is still an error line: "3 Error(s)" reports
        // something that went wrong, unlike "0 Error(s)".
        [Fact]
        public void ANonZeroCountLine_IsStillAnErrorLine()
        {
            Assert.Equal("3 Error(s)",
                LoopDriver.NormalizeFailureSignature("Build FAILED.\n       3 Error(s)\n"));
        }

        // ...but a real diagnostic wins when the output holds both, in either order: the count
        // line says how many, the diagnostic says which.
        [Fact]
        public void ARealDiagnosticLine_BeatsTheCountLine()
        {
            const string Diagnostic =
                "C:\\src\\repo\\App.cs(4,1): error CS0246: The type or namespace name 'Widget' could not be found";

            string diagnosticFirst = LoopDriver.NormalizeFailureSignature(BuildFailed(Diagnostic));
            string countFirst = LoopDriver.NormalizeFailureSignature(
                "Build FAILED.\n       1 Error(s)\n" + Diagnostic + "\n");

            Assert.Equal(Diagnostic, diagnosticFirst);
            Assert.Equal(Diagnostic, countFirst);
        }

        // ── (b) the zero-count summaries are not failures ───────────────────────────────

        // The exact line that started H-82. An output whose only "error" line is a successful
        // build's "0 Error(s)" must not be signed by it.
        [Fact]
        public void AZeroCountErrorLine_IsNotTheSignature()
        {
            string output =
                "  Determining projects to restore...\n" +
                "Build succeeded.\n" +
                "    0 Warning(s)\n" +
                "    0 Error(s)\n";

            string signature = LoopDriver.NormalizeFailureSignature(output);

            Assert.DoesNotContain("0 Error(s)", signature, StringComparison.Ordinal);
            Assert.DoesNotContain("Build succeeded", signature, StringComparison.Ordinal);
            Assert.Equal("Determining projects to restore...", signature);   // rule (c): first line
        }

        [Theory]
        [InlineData("0 Error(s)")]
        [InlineData("    0 Error(s)")]
        [InlineData("0 error(s)")]
        [InlineData("0 errors")]
        [InlineData("Build succeeded.")]
        [InlineData("Build succeeded in 2.4s")]
        public void ZeroCountSummaries_AreNotErrorLines(string line)
        {
            string output = "  something ran\n" + line + "\n";

            string signature = LoopDriver.NormalizeFailureSignature(output);

            Assert.DoesNotContain("Error(s)", signature, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("something ran", signature);
        }

        // The other side of the same rule: a NON-zero counter is never treated as a summary.
        [Theory]
        [InlineData("3 Error(s)")]
        [InlineData("       12 error(s)")]
        public void NonZeroCountLines_AreStillErrorLines(string line)
        {
            string output = "  something ran\n" + line + "\n";

            Assert.Equal(line.Trim(), LoopDriver.NormalizeFailureSignature(output));
        }

        // ── (c) the fallback, the cap and the collapse ──────────────────────────────────

        [Fact]
        public void NoErrorLineAtAll_FallsBackToTheFirstLine()
        {
            Assert.Equal("Command not found: frobnicate",
                LoopDriver.NormalizeFailureSignature("Command not found: frobnicate\nSee --help.\n"));
        }

        [Fact]
        public void WhitespaceIsCollapsed_AndTheSignatureIsStillCappedAt240()
        {
            string spaced = LoopDriver.NormalizeFailureSignature(
                "error CS0103:    The name   'x'\tdoes not exist   in the current context");
            Assert.Equal("error CS0103: The name 'x' does not exist in the current context", spaced);

            string long_ = LoopDriver.NormalizeFailureSignature("error CS0103: " + new string('x', 400));
            Assert.Equal(240, long_.Length);
            Assert.StartsWith("error CS0103: ", long_, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   \r\n  ")]
        public void BlankInput_HasNoSignature(string raw) => Assert.Null(LoopDriver.NormalizeFailureSignature(raw));

        [Fact]
        public void NullInput_HasNoSignature() => Assert.Null(LoopDriver.NormalizeFailureSignature(null!));

        // ── Through the real loop ───────────────────────────────────────────────────────

        // The job-37 job, driven with the VERBATIM outputs: three run_shell turns whose output is
        // a successful build plus a DIFFERENT failing test (xUnit v2 shape). The thrash counter
        // must stay at 1 and no research directive may be injected - under the old rule the third
        // turn tripped the nudge at "0 Error(s)".
        [Fact]
        public async Task Job37Verbatim_DifferentFailingTests_DoNotTripTheThrashGuard()
        {
            using var env = new Env();
            string[] outputs = { Job37Run1, Job37Run2, Job37Run3 };

            for (int i = 0; i < outputs.Length; i++)
            {
                string cmd = $"dotnet build -v q; dotnet test step{i}";
                env.Host.ShellResults[cmd] = (1, outputs[i]);
                await env.RunToolTurn(FailingShell(cmd));
            }

            Assert.Equal(1, env.State.RepeatedFailureCount);
            Assert.False(env.State.ResearchNudgeIssued);
            Assert.Equal(Run3Name, env.State.LastFailureSignature);
            Assert.DoesNotContain("Thrash guard", env.Host.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("STOP. The SAME failure", env.Host.Output, StringComparison.Ordinal);
        }

        // ...and the guard still works when the failure really is the same one three times: it
        // nudges, and the nudge now names the failing test instead of "0 Error(s)".
        [Fact]
        public async Task TheSameFailingTestThreeTimes_StillNudges_AndNamesTheTest()
        {
            using var env = new Env();
            LoopIterationResult last = null!;

            for (int i = 0; i < 3; i++)
            {
                string cmd = $"dotnet test step{i}";
                env.Host.ShellResults[cmd] = (1, BuildThenTest("Ns.Guard.SameTest", passed: 40 - i));
                last = await env.RunToolTurn(FailingShell(cmd));
            }

            Assert.Equal(3, env.State.RepeatedFailureCount);
            Assert.True(env.State.ResearchNudgeIssued, "the thrash nudge should have fired at 3");
            Assert.Equal("Ns.Guard.SameTest", env.State.LastFailureSignature);
            Assert.Contains("[AGENTIC] Thrash guard: same failure 3x", env.Host.Output, StringComparison.Ordinal);
            Assert.Contains("STOP. The SAME failure has now occurred 3 times in a row:",
                last.NextContextualMessage, StringComparison.Ordinal);
            Assert.Contains("Ns.Guard.SameTest", last.NextContextualMessage, StringComparison.Ordinal);
            Assert.DoesNotContain("0 Error(s)", last.NextContextualMessage, StringComparison.Ordinal);
        }
    }
}
