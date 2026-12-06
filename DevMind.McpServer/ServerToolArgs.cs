// File: ServerToolArgs.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Command-line --tools parsing for the MCP server, split out of Program.cs so it can
// be tested without launching a host (same pattern as ServerRootArgs).
//
//   --tools <name>[,<name>...]   repeatable. Limits which MCP tools the server
//                                exposes: tools/list returns only the named tools and
//                                a call to any other tool fails as an unknown tool.
//
// Names are the MCP tool names exactly as declared ([McpServerTool(Name = "...")]),
// matched case-sensitively. Whitespace around a name is ignored and empty entries
// ("a,,b", " a ") are dropped. Without --tools the server exposes every tool,
// exactly as before.
//
// An unknown name — or --tools given with no names at all — is a startup error:
// Error is non-null, Program.cs prints it to stderr and exits 2.

#nullable enable

using System.Reflection;
using ModelContextProtocol.Server;

namespace DevMind.McpServer
{
    /// <summary>
    /// Outcome of parsing the --tools option. <see cref="Error"/> non-null means the
    /// process must print it and exit 2; the other members are meaningless then.
    /// </summary>
    internal sealed class ServerToolArgs
    {
        /// <summary>
        /// The allow-list of tool names (ordinal, case-sensitive), or null when no
        /// --tools flag was given — null means "expose every tool", the historical
        /// default that must not change.
        /// </summary>
        public IReadOnlySet<string>? ToolFilter { get; }

        /// <summary>
        /// Every name requested across all --tools occurrences, in order, with
        /// whitespace trimmed and empty entries dropped (duplicates possible).
        /// </summary>
        public IReadOnlyList<string> RequestedNames { get; }

        /// <summary>Fatal parse error, or null when parsing succeeded.</summary>
        public string? Error { get; }

        private ServerToolArgs(IReadOnlySet<string>? toolFilter, IReadOnlyList<string> requestedNames, string? error)
        {
            ToolFilter = toolFilter;
            RequestedNames = requestedNames;
            Error = error;
        }

        private static ServerToolArgs Fail(string error) =>
            new ServerToolArgs(null, Array.Empty<string>(), error);

        /// <summary>
        /// Parses every --tools occurrence out of <paramref name="args"/>.
        /// When <paramref name="declaredNames"/> is non-null, any requested name that
        /// is not a declared tool name is a fatal error (the message names the unknown
        /// name(s) and lists the valid names).
        /// </summary>
        public static ServerToolArgs Parse(string[]? args, IReadOnlySet<string>? declaredNames = null)
        {
            args ??= Array.Empty<string>();

            var requested = new List<string>();
            bool flagSeen = false;

            for (int i = 0; i < args.Length; i++)
            {
                if (!string.Equals(args[i], "--tools", StringComparison.OrdinalIgnoreCase))
                    continue;

                flagSeen = true;

                if (i + 1 >= args.Length)
                    return Fail(
                        "[McpServer] Error: --tools was given no value. Pass a comma-separated list " +
                        "of tool names, e.g. --tools web_search,web_fetch,read_file.");

                string rawValue = args[++i];
                foreach (var entry in rawValue.Split(','))
                {
                    string name = entry.Trim();
                    if (name.Length > 0)
                        requested.Add(name);
                }
            }

            if (!flagSeen)
                return new ServerToolArgs(null, requested, error: null);

            if (requested.Count == 0)
                return Fail(
                    "[McpServer] Error: --tools was given no tool names. Pass a comma-separated list " +
                    "of tool names, e.g. --tools web_search,web_fetch,read_file.");

            if (declaredNames != null)
            {
                var unknown = requested.Where(n => !declaredNames.Contains(n)).Distinct(StringComparer.Ordinal).ToList();
                if (unknown.Count > 0)
                {
                    string quoted = string.Join(", ", unknown.Select(n => $"'{n}'"));
                    string valid = string.Join(", ", declaredNames.OrderBy(n => n, StringComparer.Ordinal));
                    return Fail(
                        $"[McpServer] Error: --tools name(s) not declared by this server: {quoted}. " +
                        $"Valid names: {valid}.");
                }
            }

            var filter = new HashSet<string>(requested, StringComparer.Ordinal);
            return new ServerToolArgs(filter, requested, error: null);
        }

        /// <summary>
        /// The MCP tool names declared by <paramref name="toolTypes"/>: every method
        /// carrying <see cref="McpServerToolAttribute"/>, named by its explicit
        /// <c>Name</c> (falling back to the method name, as the SDK does). Reflection
        /// only — no tool instances are constructed.
        /// </summary>
        public static IReadOnlySet<string> DeclaredToolNames(params Type[] toolTypes)
        {
            var names = new SortedSet<string>(StringComparer.Ordinal);
            const BindingFlags flags =
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

            foreach (var type in toolTypes)
            {
                foreach (var method in type.GetMethods(flags))
                {
                    var attribute = method.GetCustomAttribute<McpServerToolAttribute>();
                    if (attribute == null)
                        continue;

                    names.Add(string.IsNullOrWhiteSpace(attribute.Name) ? method.Name : attribute.Name);
                }
            }

            return names;
        }

        /// <summary>
        /// Removes every tool whose name is not in <paramref name="allowed"/> from
        /// <paramref name="options"/>'s tool collection. The server reads this
        /// collection per request, so after this tools/list returns only the allowed
        /// tools and a call to any removed tool fails as an unknown tool.
        /// Returns the number of tools removed.
        /// </summary>
        public static int FilterToolCollection(McpServerOptions options, IReadOnlySet<string> allowed)
        {
            int removed = 0;
            // ToolCollection is populated by the SDK's options setup before this runs;
            // the null guard is belt-and-braces for a hand-built options instance.
            var tools = options.ToolCollection;
            if (tools == null)
                return 0;
            foreach (var tool in tools.ToArray())
            {
                if (!allowed.Contains(tool.ProtocolTool!.Name))
                {
                    tools.Remove(tool);
                    removed++;
                }
            }
            return removed;
        }
    }
}