// File: BackendConfigTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// TuiConfig "backends" / "defaultBackend" parsing: names are case-insensitive
// keys, apiKey is optional, entries without a usable endpoint are dropped, and
// invalid JSON loads as defaults (the existing failure policy, now with one
// stderr line). Pure LoadFrom tests — no process environment involved.

using System;
using System.IO;
using System.Text.Json;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class BackendConfigTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), $"devmind_backendcfg_{Guid.NewGuid():N}");
        private string FilePath => Path.Combine(_dir, "devmind.json");

        private TuiConfig Load(string json)
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(FilePath, json);
            return TuiConfig.LoadFrom(FilePath);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        [Fact]
        public void Backends_ParsesEndpointAndOptionalApiKey()
        {
            var cfg = Load("{ \"backends\": { " +
                            "\"007\": { \"endpoint\": \"http://127.0.0.1:8090/v1\", \"apiKey\": \"\" }, " +
                            "\"strata\": { \"endpoint\": \"http://127.0.0.1:8080/v1\" } }, " +
                            "\"defaultBackend\": \"007\" }");
            Assert.NotNull(cfg.Backends);
            Assert.Equal("http://127.0.0.1:8090/v1", cfg.Backends["007"].Endpoint);
            Assert.Equal("", cfg.Backends["007"].ApiKey);
            Assert.Equal("http://127.0.0.1:8080/v1", cfg.Backends["STRATA"].Endpoint);  // case-insensitive
            Assert.Equal("007", cfg.DefaultBackend);
        }

        [Fact]
        public void Backends_SlotsParsesAndClamps()
        {
            var cfg = Load("{ \"backends\": { \"a\": { \"endpoint\": \"http://h/v1\", \"slots\": 4 }, " +
                            "\"b\": { \"endpoint\": \"http://h/v1\", \"slots\": 99 }, " +
                            "\"c\": { \"endpoint\": \"http://h/v1\", \"slots\": 0 }, " +
                            "\"d\": { \"endpoint\": \"http://h/v1\", \"slots\": \"x\" }, " +
                            "\"e\": { \"endpoint\": \"http://h/v1\" } } }");
            Assert.Equal(4, cfg.Backends["a"].Slots);
            Assert.Equal(16, cfg.Backends["b"].Slots);
            Assert.Equal(1, cfg.Backends["c"].Slots);
            Assert.Equal(1, cfg.Backends["d"].Slots);
            Assert.Equal(1, cfg.Backends["e"].Slots);
        }

        [Fact]
        public void Backends_ApiKeyWhenPresentIsKept()
        {
            var cfg = Load("{ \"backends\": { \"x\": { \"endpoint\": \"http://h/v1\", \"apiKey\": \"sekret\" } } }");
            Assert.Equal("sekret", cfg.Backends["x"].ApiKey);
        }

        [Fact]
        public void Backends_EntryWithoutEndpoint_IsDropped()
        {
            var cfg = Load("{ \"backends\": { \"bad\": { \"apiKey\": \"k\" }, " +
                            "\"good\": { \"endpoint\": \"http://h/v1\" } } }");
            Assert.Single(cfg.Backends);
            Assert.Contains("good", cfg.Backends.Keys);
        }

        [Fact]
        public void AbsentBackends_IsNull()
        {
            var cfg = Load("{ \"depthCap\": 5 }");
            Assert.Null(cfg.Backends);
            Assert.Null(cfg.DefaultBackend);
        }

        [Fact]
        public void EmptyBackendsBlock_IsNull()
        {
            var cfg = Load("{ \"backends\": {} }");
            Assert.Null(cfg.Backends);
        }

        [Fact]
        public void InvalidJson_LoadsAsDefaults()
        {
            var cfg = Load("{ not json");
            Assert.Null(cfg.Backends);
            Assert.Null(cfg.DefaultBackend);
        }

        // Presence stays observable when every entry is dropped: Backends is null but the
        // raw block keeps its entries (ResolveBackend refuses on that). {} keeps no entries.
        [Fact]
        public void OnlyUnusableEntries_BackendsNull_RawKeepsThem()
        {
            var cfg = Load("{ \"backends\": { \"bad\": { \"apiKey\": \"k\" }, \"odd\": 5 } }");
            Assert.Null(cfg.Backends);
            Assert.NotNull(cfg.BackendsRaw);
            Assert.Equal(2, cfg.BackendsRaw.Count);

            var empty = Load("{ \"backends\": {} }");
            Assert.Empty(empty.BackendsRaw);
        }
    }

    /// <summary>Save round-trips the raw "backends" block. DEVMIND_GLOBAL_DIR redirects
    /// TuiConfig's path to a temp dir, so the real devmind.json is never touched.</summary>
    [Collection(ProcessEnvironmentCollection.Name)]
    public sealed class BackendConfigSaveTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), $"devmind_backendsave_{Guid.NewGuid():N}");
        private readonly string? _priorGlobalDir = Environment.GetEnvironmentVariable("DEVMIND_GLOBAL_DIR");
        private string FilePath => Path.Combine(_dir, "devmind.json");

        public BackendConfigSaveTests()
        {
            Directory.CreateDirectory(_dir);
            Environment.SetEnvironmentVariable("DEVMIND_GLOBAL_DIR", _dir);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("DEVMIND_GLOBAL_DIR", _priorGlobalDir);
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        [Fact]
        public void Save_KeepsBlankEndpointEntriesAndUnknownFields()
        {
            File.WriteAllText(FilePath, "{ \"backends\": { " +
                "\"blank\": { \"endpoint\": \"\", \"apiKey\": \"k\" }, " +
                "\"good\": { \"endpoint\": \"http://h/v1\", \"note\": { \"x\": 1 } } }, " +
                "\"defaultBackend\": \"good\" }");
            Assert.Equal(FilePath, Path.Combine(DevMindPaths.GlobalDir, "devmind.json"));   // the seam holds

            TuiConfig.Load().Save();

            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            var backends = doc.RootElement.GetProperty("backends");
            Assert.Equal("", backends.GetProperty("blank").GetProperty("endpoint").GetString());
            Assert.Equal("k", backends.GetProperty("blank").GetProperty("apiKey").GetString());
            Assert.Equal(1, backends.GetProperty("good").GetProperty("note").GetProperty("x").GetInt32());
            Assert.Equal("good", doc.RootElement.GetProperty("defaultBackend").GetString());

            var reloaded = TuiConfig.Load();
            Assert.Single(reloaded.Backends);
            Assert.Equal("http://h/v1", reloaded.Backends["good"].Endpoint);
        }

        [Fact]
        public void Save_WithNoBackendsBlock_OmitsTheKey()
        {
            File.WriteAllText(FilePath, "{ \"depthCap\": 5 }");
            TuiConfig.Load().Save();
            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            Assert.False(doc.RootElement.TryGetProperty("backends", out _));
            Assert.False(doc.RootElement.TryGetProperty("defaultBackend", out _));
        }
    }
}
