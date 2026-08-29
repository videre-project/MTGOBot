using System;

using Bot;

using Xunit;


namespace MTGOBot.Tests;

public class GoldfishRetryPolicyTests
{
  [Theory]
  [InlineData(1, 10)]
  [InlineData(2, 20)]
  [InlineData(3, 40)]
  [InlineData(4, 60)]
  [InlineData(5, 120)]
  public void UsesTheBoundedBackoffSchedule(int retry, int expectedMinutes)
  {
    Assert.True(GoldfishRetryPolicy.TryGetDelay(retry, out TimeSpan delay));
    Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), delay);
  }

  [Theory]
  [InlineData(-1)]
  [InlineData(0)]
  [InlineData(6)]
  public void StopsOutsideTheConfiguredRetryWindow(int retry)
  {
    Assert.False(GoldfishRetryPolicy.TryGetDelay(retry, out TimeSpan delay));
    Assert.Equal(TimeSpan.Zero, delay);
  }
}
