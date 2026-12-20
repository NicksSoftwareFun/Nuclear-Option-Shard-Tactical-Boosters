# Shard Tactical Boosters

Booster jump rockets for the Shard corvette in **Nuclear Option**!

The Shard gets jump boosters built into its hull. It runs up to speed in the water, fires its boosters, leaps up to 40 km over land, bridges and islands, and lands back in the water with a suicide burn. The boosters use the Mercator's JATO fire, smoke and roar, played deeper and with a crackle.

![Shard group jump](docs/media/shard_jump_release_01.png)

## In action

[![Shard jump assault on Feldspar](docs/media/shard_jump_assault_feldspar.gif)](docs/media/shard_jump_assault_feldspar.mp4)

Click the preview for the full video.

## Features

- **Boosters cut into the hull.** Flush nozzles, like holes in the hull:
  - A large main nozzle at the stern of the keel fires down and aft for the launch.
  - A large main nozzle at the bow of the keel fires down and forward for the landing burn.
  - A small pair on the angled bow faces fires for the landing.
  - Four small midship sustainers burn through the whole flight.
  - A small aft pair fires for the launch and stays lit through the cruise.
- **A low, lumbering hop.** The arc is the lowest that clears the terrain, bridges and buildings on the way, flown at about 150 m/s with at most 2 g from the boosters.
- **A suicide-burn landing.** From 75 m both mains burn while the small nozzles trim roll and pitch in quicker and quicker pulses, putting the hull into the water at a few m/s.
- **A run-up first.** Every jump starts in the water: the Shard turns toward the landing point and runs up to full speed before it fires.
- **Effects on the water.** Rotor-wash spray and splashes where the main exhaust meets the sea. The bow spray and wake switch off while the Shard is in the air.
- **AI that uses the jump:**
  - **Route shortcuts.** An AI Shard jumps when a jump beats its sea-lane route by 25% and 2 minutes, landing on its route and carrying on.
  - **Group jumps.** Free Shards of the same side within 3 km jump together and land in formation, launching one after another 0.5 to 4 s apart.
  - **In combat.** It closes on targets but lands outside its 6 km standoff range. It breaks away toward friendly ships when badly damaged, and jumps clear when more than 6 missiles are aimed at it.
- The unit panel shows **aligning to jump** and **jumping**.

## Controls

| Input | What it does |
| --- | --- |
| Hold **J** and right-click water on the map | The selected Shards turn toward the point, run up, and jump there. They hold where they land. |
| Any other move order during the run-up | Calls the jump off. |

Jumps are 3 to 40 km. After a splashdown the boosters need 5 minutes before the next jump.

## Settings

The settings are in `BepInEx\config\nick.nuclearoption.shardjump.cfg`, created on first launch.

| Setting | Default | What it does |
| --- | --- | --- |
| Controls / JumpKey | J | Key to hold while right-clicking a jump point |
| Jump / MinRangeKm, MaxRangeKm | 3, 40 | Shortest and longest jump |
| Jump / CooldownSeconds | 300 | Time after a splashdown before the next jump |
| Jump / ArcHeight | 0.03 | Lowest top of the arc as a share of the jump distance |
| Jump / CruiseSpeed | 150 | Planned speed over the ground in m/s |
| Jump / MaxG | 2 | Booster acceleration limit in g |
| Jump / RunUpSeconds | 90 | Longest run-up before the boosters fire |
| AI / AIJumps | true | Lets AI Shards jump on their own |
| Effects / FireSize | 3 | Flame size against the JATO's own |
| Sound / RoarPitch, CrackleVolume | 0.45, 0.5 | Depth of the roar and loudness of the crackle |

## Installation

Requires BepInEx 5. Blueprinter is not needed.

Download `ShardTacticalBoosters.dll` from the [Releases](../../releases) page and put it in `Nuclear Option\BepInEx\plugins`.

In multiplayer the host flies the jumps. Every player needs the mod to see the new hull and the booster effects.

Made for Nuclear Option 0.35.2. See `CHANGELOG.txt` for the version history.

## Building

The plugin source is in `plugin`. Copy the game's `BepInEx.dll`, `0Harmony.dll`, `Assembly-CSharp.dll`, `Mirage.dll`, `UniTask.dll`, `netstandard.dll` and the listed `UnityEngine` modules into `plugin\lib`, then run `dotnet build -c Release`.

The nozzles are cut into the hull meshes with Blender by `tools/build_hull.py`, from meshes read out of the game by `tools/dump_hull.py`. The results are the `.bin` files in `plugin\Resources`, built into the DLL.
