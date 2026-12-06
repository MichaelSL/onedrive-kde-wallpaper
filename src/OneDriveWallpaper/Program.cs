// SPDX-License-Identifier: GPL-2.0-or-later
using OneDriveWallpaper.Cli;

var env = Commands.DefaultEnv();
return await Commands.InvokeAsync(Commands.Build(env), args, env);
