# PiLink: questions and notes from the Windows side

Checked against the receiver at commit 01db1f6 (installed on the Pi) and the updated agent prompt. All values in
`docs/test-vectors.json` are reproduced by `bin\Vectors.exe` (44/44, plus replay-window checks).

## 1. Control-id de-duplication after a PC app restart (still open in 01db1f6)

`daemon.py _on_control` drops any control `id` already in `ctrl_seen[peer]`, and checks that **before**
handling `hello`. Entries are only pruned when there are more than 64 of them (and older than 60 s).
The `boot` reset in the `hello` handler is therefore never reached when a restarted PC app starts its
ids at 1 again, as `client.py` does: its `hello` (id 1 or 2) is dropped as a duplicate, and so are
`share_accept` and so on, until the ids pass the old ones.

**What the Windows app does:** control ids start at a time-based value (hundredths of seconds since
2026-01-01) and keep going up, so they never repeat across restarts. Suggested receiver fix: handle
`hello` (the boot comparison) before the duplicate check, or key `ctrl_seen` by `(boot, id)`.

## 1b. Old key events replayed when a new share starts (fixed on the PC; receiver could harden)

`start_share` creates a new `Injector` with `last_seq = None`, so the first input packet of a new share
applies all 8 repeated events in it. Those are the last keys of the **previous** share (seq doesn't
reset), and they were typed again on the Pi. Found by the lossy typing test: share, type, stop,
share again. The first packet re-typed the previous run's last 4 keys.

**What the Windows app does:** it clears its repeat window whenever the pointer enters the Pi, so the
first packet carries no old events. Suggested receiver hardening: keep `last_seq` per peer and boot
across shares, or ignore the events in the first packet of a share and only reconcile `n_down`.

## Resolved by the updated spec (receiver commit 01db1f6)

- The receiver now sends `boot` in `hello`. The Windows app clears its handled-id set when that
  changes, and checks `hello` **before** the duplicate check, so a receiver restart within the
  dedupe window is handled too.
- Late **Matches** (P6 resent until acked, for up to 120 s; every P6 acked): implemented as specified.
- Combined discovery reply (pairing open plus `rtag`): treated as already paired.

## 2. Precision-touchpad scrolling

Windows delivers precision-touchpad two-finger scrolling through Direct Manipulation, not through the
low-level mouse hook, so it isn't captured by PiLink input-v1. (The current Pi Remote has a separate
touchpad helper, PiTouch, for this.) Is a scroll/gesture capability planned for a later spec?

## 3. Release hotkey default

The spec doesn't give a default. The Windows app uses LCtrl+LShift+LAlt+LWin (the same as Lan Mouse's
default release bind), and it's configurable.
