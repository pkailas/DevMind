@echo off
rem ── dm-watch launcher ───────────────────────────────────────────────────────
rem Live terminal view of DevMind delegated-task transcripts. Runs the
rem dm-watch.ps1 that sits next to this script. Put this folder on PATH
rem (it already is, for devmind/dm) and run "dm-watch" from anywhere.
rem   dm-watch                          one job at a time, notices for the others
rem   dm-watch -Job job-141             that job only, then exit
rem   dm-watch -Slot 2 [-Backend 007]   one backend slot (slots count from 0)
rem   dm-watch -Grid [-Backend 007]     Windows Terminal, one pane per slot
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0dm-watch.ps1" %*
