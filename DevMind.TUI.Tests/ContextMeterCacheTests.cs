// File: ContextMeterCacheTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// The context meter's cached-share suffix, pinned on the pure formatter:
//   cached > 0  → "124,364 / 256k (47%) · 122,366 cached"
//   cached = 0  → text is EXACTLY today's ("124,364 / 256k (47%)")
//   total unknown → "~N tok" with no cached suffix (the cached share of an
//                   estimate is not meaningful); nothing known → "".
// Colour is keyed on utilization only and does not move with the suffix.

using Xunit;

namespace DevMind.TUI.Tests
{
    public class ContextMeterCacheTests
    {
        [Fact]
        public void CachedPositive_AppendsTheCachedSuffix()
        {
            // 124,364 / 262,144 = 47.4% → 47%; 262,144 / 1024 = 256k.
            Assert.Equal(
                "124,364 / 256k (47%) · 122,366 cached",
                TuiStatusBar.FormatMeterText(124_364, 262_144, 122_366));
        }

        [Fact]
        public void CachedZero_TextIsExactlyTodays()
        {
            Assert.Equal(
                "124,364 / 256k (47%)",
                TuiStatusBar.FormatMeterText(124_364, 262_144, 0));
        }

        [Fact]
        public void UnknownTotal_NeverCarriesTheCachedSuffix()
        {
            Assert.Equal("~124,364 tok", TuiStatusBar.FormatMeterText(124_364, 0, 122_366));
            Assert.Equal("", TuiStatusBar.FormatMeterText(0, 0, 0));
        }
    }
}
