# The control protocol

A game running with the layer can be asked things and told things while it runs. `nvhdr ctl` does
it; anything else that can open a Unix socket can too. The code is `NvHdrVk.Core.Control`:
`ControlProtocol` (this document), `ControlServer` (the game's end), `ControlClient` and
`ControlSockets` (the tool's end).

## The socket

One stream socket per process: `$XDG_STATE_HOME/nv-hdr-vk/control/<process id>.sock`
(`~/.local/state/nv-hdr-vk/control/` when the variable is not set), mode 0600, in a directory that
is made with mode 0700 (one that is there already is used as it is), beside the layer's log. With neither `XDG_STATE_HOME` nor `HOME` there is no control channel.

It is not in `XDG_RUNTIME_DIR`, where such sockets usually are: inside the Steam Runtime container,
where every Proton game runs, that directory is the container's own, and a socket made in it cannot
be reached from outside. The home directory is the same on both sides. A game that is killed leaves
its socket's file behind, and in this directory it stays after a logout: the next game that starts
with the layer removes the files nobody listens on, and so does `nvhdr ctl`.

The game has no thread for it. It looks at the socket when it presents a frame: twenty times a
second while nobody is connected, and with every present (at most once a millisecond) while
somebody is. So a client's first request waits up to a twentieth of a second and one present, and
what it sends after that is answered at the game's next present. Any present of the game will do,
converted or not, once it has had a swapchain. A game that presents nothing (loading, paused,
minimised) does not answer until it does. `nvhdr ctl` gives it two seconds.

A game whose swapchains the layer had to leave as they are (it does its own HDR, the display offers
none) has its socket all the same: `status` says which swapchains were left alone and why
(`left_alone=d1-s1 1920x1080 B8G8R8A8Unorm reason=no-hdr-format`, and a `why=d1-s1` line with the
reason as a sentence and what to do about it), and its menu opens and says the same. Only a layer told to pass everything through (`NV_HDR_VK_PASS_THROUGH=1`) makes no socket.

A request is carried out only while its client is still connected. A client that sends a request
and closes the socket without waiting for the answer (as `nvhdr ctl` does when its two seconds are
up) has, when the game next looks, asked for nothing. A client that only shuts down its sending
side, as `socat` does at the end of its input, is answered.

A socket file whose game has gone refuses connections. Whoever finds one may remove it; `nvhdr ctl`
does. A new process with the same id replaces it. A socket's file appears under its name only once
it is listening, so one that refuses is never a game that is just starting.

Limits, all on the game's side, so that no client can hold up a frame:

- Four clients at once. One more is sent `error busy` and closed.
- A request line is at most 1024 bytes with its line feed. A longer one is answered with
  `error line too long` and the client is closed.
- A client that sends nothing for five seconds is closed.
- An answer is written in one piece. A client that has stopped reading, so that the answer does not
  fit in the socket, is closed.
- At most four requests of one client are answered per present; the rest wait for the next.

## Requests and answers

UTF-8 text. A request is one line ending in a line feed (a carriage return before it is ignored):
a word, then its arguments, separated by spaces. Control characters are not allowed in it.

The answer is zero or more data lines, each beginning with one space, and then exactly one final
line: `ok`, `ok <text>` or `error <text>`. Every request line gets an answer, an empty line and a
malformed one included (`error ...`), and the connection stays usable after an error. Requests may
be sent one after another without waiting; they are answered in order.

Settings have the names and take the values of `nvhdr settings keys` (`SettingsKeys` in the code).
`get` reports all of them; `set` and `unset` take only the `hdr.` settings, the others being read
when a game starts (and again at a `save`: see below).

| Request | Does | Answer |
| --- | --- | --- |
| `ping` | Nothing | `ok nv-hdr-vk 1` (the protocol's version) |
| `status` | | A data line for each of `pid`, `executable`, `steam_app_id`, `profile`, `live` (the settings changed while the game runs) and what the layer says of its swapchains (the converted ones, and for each one that is not a `left_alone` line with the reason's code and a `why` line with the reason in words and what to do about it), converter (`converter=trueHdr` when TrueHDR converts, `sdrInHdr` when the picture is shown inside HDR as SDR, and `truehdr_failure` with the reason when TrueHDR cannot convert it), table, what the desktop says of the display (`display=max 800 reference 500 picture_reference 203 peak_here 325 matching_peak_nits 400`: the display's most and what it shows a picture's reference white at, in its own nits, that reference white in the picture's nits (203, or `kwinrc`'s for a Proton game on KDE), where in the picture's nits its peak is reached, and the `hdr.peakNits` that matches it; `display=unknown` where the desktop does not say) and menu (`menu=open`, `closed` or `unavailable`, and `menu_problem` when it cannot be had, cannot be drawn on a swapchain, or was closed by a failure), as `key=value`; then `ok` |
| `get` | | A data line `name=value` for every setting, as now in force; then `ok` |
| `get <name>` | | `ok <value>` (`ok` alone when the value is empty) |
| `set <name> <value>` | Changes a setting from the next frame until the game ends. The value is the rest of the line | `ok` |
| `unset <name>` | Takes that change back: what the settings file, the game's profile and the environment say applies again | `ok` |
| `unset` | Takes every change back | `ok` |
| `toggle` | Switches `hdr.enabled` | `ok on` or `ok off` |
| `save` | Writes the changes to the settings file, for every game | `ok <what was saved, and where>` |
| `save game` | Writes them to the running game's profile. The menu's own settings (`overlay.*`) are every game's and go to the file's own section either way; the answer says which went where | the same |
| `menu` | Opens the menu drawn over the game, or closes it when it is open, as the menu's hotkey does | `ok open` or `ok closed`; `error` with the reason when the menu cannot be had (Dear ImGui's library is not beside the layer, or cannot be loaded) |
| `menu open`, `menu close` | Opens it, or closes it, whichever it was | the same |
| `dump-frame [<path prefix>]` | Asks for the next converted frame to be written to files whose names begin with the prefix, which must be an absolute path; without one the layer chooses (under its state directory) | `ok <prefix>` |

The frame is written by the game's next converted present, which is after the answer. Until then `status` has
`dump=pending`; afterwards `dump=<the files' name without its extension>` (the HDR10 picture is `.r10`, the game's
own picture `.rgba` or `.bgra` beside it), or `dump_failure=<why>`.

A value that a setting does not take is refused with the sentence `nvhdr settings set` would print:

```
> set hdr.peakNits 80
< error '80' is not a value for hdr.peakNits: expected 400 to 2000.
> set hdr.peakNits 800
< ok
> get hdr.peakNits
< ok 800
> status
<  pid=41234
<  executable=vkcube
<  steam_app_id=none
<  profile=none
<  live=hdr.peakNits
<  ...
< ok
```

## Saving

`save` reads the settings file again, lays the live changes into it (the global section, or the
game's profile: the one named after its executable, or the one for its Steam app id when the file
already has that) and replaces the file in one step, exactly as `nvhdr settings set [--game]` would
have. A file with comments, with settings this version does not know, or that is not JSON is left
alone and the answer says so.

A saved change is no longer a live one, with one exception: where the game's profile or an
`NV_HDR_VK_` variable says something else about that setting, the saved value would not be the one in
force, so the change stays live as well and the picture does not change at the moment of saving.

By the same reading of the file, whatever else was saved to it since the game started applies to
the game from then on.

## With no tool at hand

```
$ printf 'toggle\n' | socat - UNIX-CONNECT:$HOME/.local/state/nv-hdr-vk/control/41234.sock
ok off
```
