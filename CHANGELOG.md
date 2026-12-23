# Changelog

## 1.0.4

- Remove the native window frame and replace resizing with a dark client-area resize grip on all four sides and corners.
- Retain extraction, repack, editing and Guardian visual workflows.
- Add a Windows x64 self-contained single-file publish profile, a release-candidate build script and a manual GitHub Actions build.
- Remove internal test fixtures, logs and asset-generation tools from the public source distribution. Retain all runtime assets.

Portable tests previously passed; native Windows execution and visual validation are required before releasing the candidate.
