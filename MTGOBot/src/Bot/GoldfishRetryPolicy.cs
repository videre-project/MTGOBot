/** @file
  Copyright (c) 2026, Cory Bennett. All rights reserved.
  SPDX-License-Identifier: Apache-2.0
**/

using System;


namespace Bot;

public static class GoldfishRetryPolicy
{
  public static readonly TimeSpan[] Delays =
  [
    TimeSpan.FromMinutes(10),
    TimeSpan.FromMinutes(20),
    TimeSpan.FromMinutes(40),
    TimeSpan.FromHours(1),
    TimeSpan.FromHours(2)
  ];

  public static bool TryGetDelay(int retry, out TimeSpan delay)
  {
    if (retry < 1 || retry > Delays.Length)
    {
      delay = default;
      return false;
    }

    delay = Delays[retry - 1];
    return true;
  }
}
