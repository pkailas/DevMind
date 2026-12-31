// File: BackendSlotsCoreTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Sticky id_slot and per-job nearline isolation: a headless session's
// NearlineCache spills under its job id, not the process-wide SessionId.

using System;
using System.IO;
using System.Reflection;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class BackendSlotsCoreTests
    {
        [Fact]
        public void NearlineCache_SetSessionFolderId_UsesJobId()
        {
            var cache = new NearlineCache();
            cache.SetSessionFolderId("job-42");
            Assert.Equal("job-42", cache.FolderIdForTest);
        }

        [Fact]
        public void NearlineCache_DefaultFolderId_IsSessionId()
        {
            var cache = new NearlineCache();
            Assert.Equal(SessionId.Get(), cache.FolderIdForTest);
        }

        [Fact]
        public void LlmClient_IdSlot_IsSentWhenSet_OmittedWhenNull()
        {
            var client = new LlmClient(new HeadlessOptions());
            var method = typeof(LlmClient).GetMethod("BuildRequestJson",
                BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(method);

            client.IdSlot = 2;
            string json = (string)method.Invoke(client, new object[] { "", false, 0 })!;
            Assert.Contains("\"id_slot\":2", json);

            client.IdSlot = null;
            string json2 = (string)method.Invoke(client, new object[] { "", false, 0 })!;
            Assert.DoesNotContain("id_slot", json2);
        }
    }
}
