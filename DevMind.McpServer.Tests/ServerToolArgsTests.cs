// File: ServerToolArgsTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Guards the --tools option: a repeatable, comma-separated allow-list of declared MCP
// tool names that limits which tools the server exposes.
//
//   - No --tools at all  -> ToolFilter is null: every tool is exposed (the default
//     behaviour, which must not change).
//   - --tools a,b --tools c -> filter {a, b, c}; whitespace and empty entries ignored.
//   - Unknown name, or --tools with no names -> fatal Error naming the problem and the
//     valid names, so Program.cs can refuse the start with exit 2.
//   - FilterToolCollection removes exactly the non-allowed tools from the SDK's
//     McpServerOptions.ToolCollection — the collection the server reads per request,
//     so removed tools vanish from tools/list and their calls fail as unknown tools.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Xunit;

namespace DevMind.McpServer.Tests
{
    /// <summary>Minimal tool class for the DI-wiring test — no DevMind dependencies.</summary>
    [McpServerToolType]
    public sealed class FilterProbeTools
    {
        [McpServerTool(Name = "alpha")]
        public static string Alpha() => "alpha-result";

        [McpServerTool(Name = "beta")]
        public static string Beta() => "beta-result";

        [McpServerTool(Name = "gamma")]
        public static string Gamma() => "gamma-result";
    }

    public class ServerToolArgsTests
    {
        private static readonly IReadOnlySet<string> Declared =
            new HashSet<string>(new[] { "alpha", "beta", "gamma" }, StringComparer.Ordinal);

        // ── Default: no --tools flag = every tool (must not change) ──────────────

        [Fact]
        public void NoFlag_ToolFilterIsNull_EveryToolExposed()
        {
            var parsed = ServerToolArgs.Parse(new[] { "--dir", @"C:\some\dir" }, Declared);

            Assert.Null(parsed.Error);
            Assert.Null(parsed.ToolFilter);
            Assert.Empty(parsed.RequestedNames);
        }

        // ── Parsing: comma lists, repetition, whitespace, empty entries ──────────

        [Fact]
        public void CommaList_IsTheFilter()
        {
            var webDeclared = new HashSet<string>(new[] { "web_search", "web_fetch", "read_file" }, StringComparer.Ordinal);
            var parsed = ServerToolArgs.Parse(new[] { "--tools", "web_search,web_fetch,read_file" }, webDeclared);

            Assert.Null(parsed.Error);
            Assert.NotNull(parsed.ToolFilter);
            Assert.Equal(new[] { "read_file", "web_fetch", "web_search" }, parsed.ToolFilter!.OrderBy(n => n, StringComparer.Ordinal));
            Assert.Equal(new[] { "web_search", "web_fetch", "read_file" }, parsed.RequestedNames);
        }

        [Fact]
        public void RepeatedFlag_UnionOfAllOccurrences()
        {
            var parsed = ServerToolArgs.Parse(new[] { "--tools", "alpha,beta", "--tools", "gamma" }, Declared);

            Assert.Null(parsed.Error);
            Assert.Equal(new[] { "alpha", "beta", "gamma" }, parsed.RequestedNames);
            Assert.Equal(3, parsed.ToolFilter!.Count);
            Assert.Contains("beta", parsed.ToolFilter);
        }

        [Fact]
        public void WhitespaceAroundNames_IsIgnored()
        {
            var parsed = ServerToolArgs.Parse(new[] { "--tools", " alpha , beta " }, Declared);

            Assert.Null(parsed.Error);
            Assert.Equal(new[] { "alpha", "beta" }, parsed.RequestedNames);
        }

        [Fact]
        public void EmptyEntries_AreIgnored()
        {
            var parsed = ServerToolArgs.Parse(new[] { "--tools", "alpha,,  ,beta," }, Declared);

            Assert.Null(parsed.Error);
            Assert.Equal(new[] { "alpha", "beta" }, parsed.RequestedNames);
            Assert.Equal(2, parsed.ToolFilter!.Count);
        }

        [Fact]
        public void ToolsFlag_IsParsedWhereverItAppears_AmongOtherArgs()
        {
            var parsed = ServerToolArgs.Parse(
                new[] { "--dir", @"C:\a", "--tools", "alpha", "--dir", @"C:\b", "--tools", "gamma" }, Declared);

            Assert.Null(parsed.Error);
            Assert.Equal(new[] { "alpha", "gamma" }, parsed.RequestedNames);
        }

        // ── Errors: no names, missing value, unknown names ───────────────────────

        [Fact]
        public void ToolsFlagWithNoValue_IsAnError()
        {
            var parsed = ServerToolArgs.Parse(new[] { "--dir", @"C:\a", "--tools" }, Declared);

            Assert.NotNull(parsed.Error);
            Assert.Contains("--tools", parsed.Error);
            Assert.Null(parsed.ToolFilter);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(",,")]
        [InlineData(" , , ")]
        public void ToolsFlagWithNoNames_IsAnError(string value)
        {
            var parsed = ServerToolArgs.Parse(new[] { "--tools", value }, Declared);

            Assert.NotNull(parsed.Error);
            Assert.Contains("no tool names", parsed.Error);
            Assert.Null(parsed.ToolFilter);
        }

        [Fact]
        public void UnknownName_RefusesStart_NamingTheUnknownAndListingValidNames()
        {
            var parsed = ServerToolArgs.Parse(new[] { "--tools", "alpha,web_search" }, Declared);

            Assert.NotNull(parsed.Error);
            string unknownPart = UnknownPart(parsed.Error!);
            string validPart = SplitValidNames(parsed.Error!);

            Assert.Contains("'web_search'", unknownPart);   // the unknown name, quoted
            Assert.DoesNotContain("'alpha'", unknownPart);  // alpha is known: not listed as unknown
            foreach (var valid in new[] { "alpha", "beta", "gamma" })
                Assert.Contains(valid, validPart);
        }

        [Fact]
        public void NamesAreCaseSensitive_WrongCaseIsAnUnknownName()
        {
            var parsed = ServerToolArgs.Parse(new[] { "--tools", "Alpha" }, Declared);

            Assert.NotNull(parsed.Error);
            Assert.Contains("Alpha", parsed.Error);
        }

        /// <summary>The portion of the error after "Valid names:" — where only known names appear.</summary>
        private static string SplitValidNames(string error)
        {
            int idx = error.IndexOf("Valid names:", StringComparison.Ordinal);
            Assert.True(idx >= 0, "error must list the valid names");
            return error[(idx + "Valid names:".Length)..];
        }

        /// <summary>The portion of the error before "Valid names:" — where unknown names are quoted.</summary>
        private static string UnknownPart(string error)
        {
            int idx = error.IndexOf("Valid names:", StringComparison.Ordinal);
            Assert.True(idx >= 0, "error must list the valid names");
            return error[..idx];
        }

        // ── Declared names come from the real tool classes ───────────────────────

        [Fact]
        public void DeclaredToolNames_RealToolClasses_IncludeTheDocumentedNames()
        {
            var declared = ServerToolArgs.DeclaredToolNames(typeof(DevMindTools), typeof(AgentTaskTools));

            foreach (var name in new[] { "web_search", "web_fetch", "read_file", "devmind_task_start" })
                Assert.Contains(name, declared);

            Assert.All(declared, n => Assert.False(string.IsNullOrWhiteSpace(n)));
        }

        // ── Filtering: the collection keeps exactly the named tools ──────────────

        private static McpServerTool MakeTool(string name) =>
            McpServerTool.Create((Func<string>)(() => name + "-result"),
                new McpServerToolCreateOptions { Name = name });

        private static McpServerOptions OptionsWithThreeTools()
        {
            // A bare McpServerOptions leaves ToolCollection null — the SDK's options
            // setup assigns it — so build one explicitly, as the setup would.
            var options = new McpServerOptions
            {
                ToolCollection = new McpServerPrimitiveCollection<McpServerTool>(null)
            };
            options.ToolCollection!.Add(MakeTool("alpha"));
            options.ToolCollection.Add(MakeTool("beta"));
            options.ToolCollection.Add(MakeTool("gamma"));
            return options;
        }

        [Fact]
        public void FilterToolCollection_KeepsExactlyTheNamedTools()
        {
            var options = OptionsWithThreeTools();
            var allowed = new HashSet<string>(new[] { "alpha", "gamma" }, StringComparer.Ordinal);

            int removed = ServerToolArgs.FilterToolCollection(options, allowed);

            Assert.Equal(1, removed);
            var names = options.ToolCollection!.ToArray()
                .Select(t => t.ProtocolTool!.Name)
                .OrderBy(n => n, StringComparer.Ordinal);
            Assert.Equal(new[] { "alpha", "gamma" }, names);
        }

        [Fact]
        public void FilterToolCollection_AllAllowed_RemovesNothing()
        {
            var options = OptionsWithThreeTools();

            int removed = ServerToolArgs.FilterToolCollection(options, Declared);

            Assert.Equal(0, removed);
            Assert.Equal(3, options.ToolCollection!.Count);
        }

        [Fact]
        public void DiWiring_PostConfigureFilter_ExposesExactlyTheNamedTools()
        {
            // Mirrors Program.cs: register every tool via WithTools, then filter the
            // options' tool collection with PostConfigure. Resolving the options runs
            // the SDK's DI-based setup plus the PostConfigure — the same path the
            // server takes at startup.
            var services = new ServiceCollection();
            services.AddMcpServer()
                .WithTools<FilterProbeTools>();
            services.PostConfigure<McpServerOptions>(options =>
                ServerToolArgs.FilterToolCollection(options,
                    new HashSet<string>(new[] { "alpha", "gamma" }, StringComparer.Ordinal)));

            using var provider = services.BuildServiceProvider();
            var options = provider.GetRequiredService<IOptions<McpServerOptions>>().Value;

            var names = options.ToolCollection!.ToArray()
                .Select(t => t.ProtocolTool!.Name)
                .OrderBy(n => n, StringComparer.Ordinal);
            Assert.Equal(new[] { "alpha", "gamma" }, names);
        }
    }
}