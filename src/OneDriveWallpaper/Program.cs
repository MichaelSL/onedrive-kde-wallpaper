// SPDX-License-Identifier: GPL-2.0-or-later
using OneDriveWallpaper;

// Temporary minimal argument handling; replaced by the CLI in Task 11.
if (args.Contains("--version"))
{
    Console.WriteLine(VersionInfo.Display);
}
