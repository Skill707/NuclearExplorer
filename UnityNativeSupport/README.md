# NuclearExplorer aircraft data

Install this folder as a local Unity package to open NuclearExplorer aircraft
`.asset` and `.prefab` files with their data components available in the Unity
Editor. The package contains NuclearExplorer's data types only; it does not
include Nuclear Option assemblies or game resources.

The `.asset` files use data-only ScriptableObjects. Prefab hierarchies use Unity
GameObjects and Transforms, with game component data stored in NuclearPrefabNode
records. Game components and resource references are restored by NuclearExplorer
in the game, so they do not appear as the original scripts or assets in the Editor.
Reordering existing objects, changing transforms or editing existing data records
is supported by the reader. Adding objects, other components or nested prefabs is
not supported and will cause loading to fail instead of silently discarding them.
