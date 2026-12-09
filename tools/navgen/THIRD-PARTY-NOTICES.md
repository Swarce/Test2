# Third-party notices (tools/navgen)

## DotRecast

`Cnr.NavGen` references the NuGet packages DotRecast.Recast and DotRecast.Core 2026.3.1
(https://github.com/ikpil/DotRecast, packaged commit 16976369bebab455b59bcb93c799c775a91d816d). The packages carry no
license metadata; the repository's LICENSE.txt at that commit is the zlib license:

```
Copyright (c) 2015 Mikko Mononen memon@inside.org, Piotr Piastucki, choi ikpil ikpil@naver.com

This software is provided 'as-is', without any express or implied
warranty.  In no event will the authors be held liable for any damages
arising from the use of this software.

Permission is granted to anyone to use this software for any purpose,
including commercial applications, and to alter it and redistribute it
freely, subject to the following restrictions:

1. The origin of this software must not be misrepresented; you must not
claim that you wrote the original software. If you use this software
in a product, an acknowledgment in the product documentation would be
appreciated but is not required.
2. Altered source versions must be plainly marked as such, and must not be
misrepresented as being the original software.
3. This notice may not be removed or altered from any source distribution.
```

## Recast & Detour (lineage)

DotRecast is a port of Recast & Detour (https://github.com/recastnavigation/recastnavigation), zlib license,
Copyright (c) 2009 Mikko Mononen memon@inside.org. `Nav/VandRebuild.cs` re-implements, in its own code, the
behaviour of Recast's `triangulateHull` (its older form) and Detour's `createBVTree`/`subdivide`, so that rebuilt
tiles match the Unity tile format; same license terms as above.

`MsvcQsort` emulates the behaviour of the Microsoft C runtime `qsort` (median-of-three quicksort with a selection
sort for small partitions) so that bounding-volume trees match tiles baked on Windows. It is written from the
algorithm; no Microsoft source is included.
