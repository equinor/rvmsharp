# Cad Reveal Composer

The Cad Reveal Composer project uses the rvmsharp parser to read RVM data, and converts the data into the Reveal v8
format - ready for use in the Reveal 3D viewer.

#### Abbreviations

- Cognite Reveal: open source graphics engine
- PDMS: Plant Design Management System
- RVM: AVEVA Plant Design Management System Model project file
- OBJ file: contains meshes, text format

## Input

Geometry data is read from RVM files and PDMS metadata from TXT files (tag data and node hierarchy).

## Output

| File               | Note                                                                     |
|--------------------|--------------------------------------------------------------------------|
| hierarchy.db       | SQLite database, contains node metadata. Used by hierarchy REST service. |
| initialCamera.json | Initial camera position for the 3D model. Automatically calculated.      |
| sector.json        | Describes all sectors (Cognite Reveal format).                           |

- .glb files together constitutes the 3D model, including the primitives using gltf extensions.

## Usage

Run a conversion from the repository root:

```sh
dotnet run -c Release --project CadRevealComposer.Exe -- -i path/to/input -o path/to/output --ProjectId 1 --ModelId 1 --RevisionId 1  --SimplificationThreshold 0.01
```

To see all available parameters and their descriptions:

```sh
dotnet run -c Release --project CadRevealComposer.Exe -- --help
```

## Dev Tools

### DevPrimitiveCache

CadRevealComposer uses `protobuf-net` to save the processed geometry (`APrimitive[]`) just before sector splitting.
This lets developers test changes to sector splitting and export without parsing the input files and processing
the geometry on every run. The protobuf attributes on the [primitive types](../CadRevealComposer/Primitives/APrimitive.cs)
describe this developer cache, not the Reveal output format.

Pass `--DevPrimitiveCacheFolder` with an absolute or relative path to enable caching. The first run processes the
input normally and writes `<input-folder-name>.primitivecache` in that directory. Subsequent runs load the cached
primitives and go straight to sector splitting and export, skipping model metadata and hierarchy database generation.

**For development only.** The cache uses only the input folder name and is not automatically invalidated.
Delete the cache file if it fails to load or if you change the input, primitive definitions, or any code or options
that affect how primitives are built. A stale cache can load successfully but produce incorrect results.

## Processing pipeline

#### Sector splitting

Cognite Reveal has a concept of sectors as a means to control loading and unloading of memory and GPU resources. Sectors
can be loaded and unloaded as Cognite Reveal sees fit.

> NOTE: Sectors may or may not overlap.

As of now Cad Reveal Composer recursively splits space into eight subvoxels using X/Y/Z midpoint.

#### Geometry: tessellation

`RvmPyramid` and `RvmFacetGroup` are tessellated into meshes.

#### Geometry: instance matching

Both `RvmPyramid` and `RvmFacetGroup` are processed to find equal geometries. Equal geometries meaning they have the
same shape, but may be offset with regards to translation, rotation and scale within the model.

The corresponding transformation matrix is calculated and applied at runtime. Instancing of geometries is a generic
feature of graphics APIs (DirectX, OpenGL, WebGL etc.).

## Cognite Reveal graphics performance: a note on instancing

Instancing can be used to reduce the amount of memory needed. Instead of having the same identical mesh X number of
times in memory, it can be reduced to a single mesh in memory.
But this comes at a cost in draw performance. Every instanced mesh gives a corresponding draw call. This is in contrast
to meshes which are NOT instanced. They are all combined and drawn in a single draw call.
