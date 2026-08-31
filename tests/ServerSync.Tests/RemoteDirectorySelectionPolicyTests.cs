using FluentAssertions;
using ServerSync.Core.Services;
using Xunit;

namespace ServerSync.Tests;

public class RemoteDirectorySelectionPolicyTests
{
    [Fact]
    public void RefreshingItemsSource_DoesNotPersistAutomaticSelection()
    {
        RemoteDirectorySelectionPolicy
            .ShouldPersistSelection("first-child", isRefreshing: true)
            .Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptySelection_DoesNotPersist(string? value) =>
        RemoteDirectorySelectionPolicy
            .ShouldPersistSelection(value, isRefreshing: false)
            .Should().BeFalse();

    [Fact]
    public void UserSelection_IsPersisted()
    {
        RemoteDirectorySelectionPolicy
            .ShouldPersistSelection("project", isRefreshing: false)
            .Should().BeTrue();
    }
}
