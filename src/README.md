# Source projects

The solution is a modular monolith. Infrastructure projects depend on `PhotoIdentity.Core`; Core does not depend on infrastructure.

Feature modules (split out of Core one at a time, see [ADR-0014](../docs/decisions/ADR-0014-target-module-layout.md)):

- `PhotoIdentity.Captioning`
- `PhotoIdentity.Catalog`
- `PhotoIdentity.Collections`
- `PhotoIdentity.Faces`
- `PhotoIdentity.Video`

Shared host libraries:

- `PhotoIdentity.VideoProcessing`

Executable composition roots:

- `PhotoIdentity.Cli`
- `PhotoIdentity.Worker`
- `PhotoIdentity.Api`
- `PhotoIdentity.Web`

Infrastructure adapters:

- `PhotoIdentity.Persistence.Postgres`
- `PhotoIdentity.Source.Local`
- `PhotoIdentity.Source.OneDriveSync`
- `PhotoIdentity.Imaging.OpenCv`
- `PhotoIdentity.Recognition.Onnx`
- `PhotoIdentity.Transfer.Bundles`
