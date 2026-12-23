# Blender IK solver

This directory contains Blender's legacy IK solver from commit
`23eeb275b894cde847eb2f3a17d1bb046c4ac9f0`, built as a Windows x64 DLL.
The original source is available at
https://github.com/blender/blender/tree/23eeb275b894cde847eb2f3a17d1bb046c4ac9f0/intern/iksolver.
The source files retain their GPL-2.0-or-later notices; NuclearExplorer is GPL-3.0.

The DLL uses Eigen commit `8a1083e9bf41b91fdea6546681f806154efdc25a`, the version
specified by Blender, with `EIGEN_MPL2_ONLY` enabled. Eigen's license files are
included here. `Build-NativeIK.ps1` downloads and verifies that exact Eigen source
when rebuilding the DLL; the normal managed build uses the included DLL directly.

The DLL is embedded in the mod and loaded in-process. Blender is used when a
`.blend` is imported, not when an imported rig's IK is evaluated.
