// File: BackendConfigTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// TuiConfig "backends" / "defaultBackend" parsing: names are case-insensitive
// keys, apiKey is optional, entries without a usable endpoint are dropped, and
// invalid JSON loads as defaults (the existing failure policy, now with one
// stderr line). Pure LoadFrom tests — no process environment involved.

using System;
using System.IO;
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
    }
}
