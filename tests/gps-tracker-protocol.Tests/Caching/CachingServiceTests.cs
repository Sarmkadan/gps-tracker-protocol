#nullable enable

// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// Caching service unit tests
// =====================================================================

namespace GpsTrackerProtocol.Tests.Caching;

using System.Collections;
using System.Reflection;
using FluentAssertions;
using GpsTrackerProtocol.Caching;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

public class CachingServiceTests
{
    private static CachingService CreateSut() =>
        new(Substitute.For<ILogger<CachingService>>());

    private static int InternalEntryCount(CachingService sut)
    {
        var field = typeof(CachingService).GetField("_cache", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("CachingService._cache field not found");
        return ((IDictionary)field.GetValue(sut)!).Count;
    }

    [Fact]
    public void Set_ShouldRemoveExpiredEntries_WhenSweepRuns_WithoutBeingRead()
    {
        var sut = CreateSut();
        sut.Set("short-lived", 42, TimeSpan.FromMilliseconds(1));
        Thread.Sleep(10);

        // Enough writes to trigger at least one amortized sweep; none of them read "short-lived".
        for (var i = 0; i < 10_000; i++)
            sut.Set($"key:{i}", i);

        InternalEntryCount(sut).Should().Be(10_000);
    }

    [Fact]
    public void TryGet_ShouldReturnFalse_WhenStoredTypeDoesNotMatch()
    {
        var sut = CreateSut();
        sut.Set("number", 7);

        var found = sut.TryGet<string>("number", out var value);

        found.Should().BeFalse();
        value.Should().BeNull();
    }

    [Fact]
    public void TryGet_ShouldReturnFalse_WhenNullStoredForValueType()
    {
        var sut = CreateSut();
        sut.Set<int?>("nullable-int", null);

        var found = sut.TryGet<int>("nullable-int", out var value);

        found.Should().BeFalse();
        value.Should().Be(0);
    }

    [Fact]
    public void TryGet_ShouldReturnTrueWithNull_WhenNullStoredForReferenceType()
    {
        var sut = CreateSut();
        sut.Set<string?>("nullable-string", null);

        var found = sut.TryGet<string?>("nullable-string", out var value);

        found.Should().BeTrue();
        value.Should().BeNull();
    }

    [Fact]
    public void GetAllKeys_ShouldExcludeExpiredKeys()
    {
        var sut = CreateSut();
        sut.Set("live", "value");
        sut.Set("dead", "value", TimeSpan.FromMilliseconds(1));
        Thread.Sleep(10);

        var keys = sut.GetAllKeys().ToList();

        keys.Should().Contain("live");
        keys.Should().NotContain("dead");
    }

    [Fact]
    public async Task InMemoryDistributedCacheGetAsync_ShouldReturnDefault_WhenKeyMissing()
    {
        var cache = new InMemoryDistributedCache(CreateSut());

        var value = await cache.GetAsync<string>("missing");
        var number = await cache.GetAsync<int>("missing");

        value.Should().BeNull();
        number.Should().Be(0);
    }
}
