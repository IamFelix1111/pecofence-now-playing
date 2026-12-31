:: SPDX-License-Identifier: LGPL-3.0-or-later
@echo off
rem The script of a PecoFence script fence: it runs the program next to it and ends with it.
rem PecoFence reads the two tags after "exit /b" from this file (cmd never gets that far):
rem they make the fence a streaming one, called 正在播放.
"%~dp0PfNowPlaying.exe" %*
exit /b
<pecofence.type>streamable</pecofence.type>
<pecofence.title>正在播放</pecofence.title>
