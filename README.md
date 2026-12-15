# VideoEditor

Trim, resize and re-encode videos to fit a size limit (e.g. Discord's), with GPU encoding, per-track audio mixing and loudness normalization.

## Download

Get **VideoEditor-x.y.z.zip** from the [Releases](https://github.com/AzizKri/VideoEditor/releases) page, unzip it anywhere and run `VideoEditor.exe`. No installation and nothing else is needed (.NET is included).

If Windows shows "Windows protected your PC", click **More info**, then **Run anyway** (the app isn't code-signed yet).

## Making a release

1. Push a version tag:
   ```
   git tag v2.0.0
   git push origin v2.0.0
   ```
2. The [Release workflow](.github/workflows/release.yml) builds the zip and publishes it as a GitHub release for that tag, with SHA-256 hashes in the notes. To test a build without releasing, run the workflow by hand from the Actions tab and download its artifact.

Building locally: publish with the `Portable` profile (Visual Studio: right-click the project, Publish), or `dotnet publish VideoEditor -p:PublishProfile=Portable`. The output is in `VideoEditor/bin/publish/portable/`.

The bundled ffmpeg is a trimmed custom build; see [tools/build-ffmpeg.sh](tools/build-ffmpeg.sh) to rebuild it.
