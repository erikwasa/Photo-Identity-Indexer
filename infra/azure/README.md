# Azure caption app

`caption-app.bicep` defines the temporary caption Container App that [ADR-0011](../../docs/decisions/ADR-0011-operator-authorized-caption-burst-bridge.md)
and [ADR-0013](../../docs/decisions/ADR-0013-optional-operator-controlled-remote-compute.md) allow. Nothing in the app, the
tests or CI deploys it. For running a caption burst, see the
[caption burst runbook](../../docs/operations/azure-caption-burst-bridge.md).

It defines only the Container App. These must already exist in the resource group, and the runbook shows how to create them:

- the Container Apps environment with the `gpu-t4` workload profile;
- the environment storage `ollamamodels`, backed by the Azure Files share with the model;
- the container registry with its admin user enabled, and the `pi-ollama:investigation` image.

No secret is stored or passed in: Azure looks up the registry password during the deployment.

## Deploy

Use PowerShell in the repository root, on a computer with access to the Azure account. Run the blocks one at a time,
because `az login` and the preview wait for your answer. Sign in first:

```powershell
az login
```

Then deploy. This keeps the allow rules the app has now, shows a preview, and asks before it changes anything. It doesn't
send photos or touch the catalogue.

```powershell
$rg = 'rg-photoidentity-captions'

$current = az containerapp ingress access-restriction list -g $rg -n pi-ollama-t4 -o json | Out-String | ConvertFrom-Json
$rules = @($current | ForEach-Object {
  @{ name = $_.name; description = "$($_.description)"; ipAddressRange = $_.ipAddressRange }
})
$parameterFile = Join-Path $env:TEMP 'caption-app.parameters.json'
@{
  '$schema'      = 'https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#'
  contentVersion = '1.0.0.0'
  parameters     = @{ allowedIpRules = @{ value = $rules } }
} | ConvertTo-Json -Depth 10 | Set-Content $parameterFile -Encoding UTF8

az deployment group create -g $rg -n caption-app -f infra/azure/caption-app.bicep -p "@$parameterFile" --confirm-with-what-if
```

Afterwards, delete the temporary file, which holds the allowed addresses:

```powershell
Remove-Item $parameterFile
```

To create the app from scratch, set `$rules` by hand, for example
`$rules = @(@{ name = 'PhotoIdentity-PC'; description = ''; ipAddressRange = '<public-ip>/32' })`. Never commit real addresses.

**The preview** should change nothing that matters. It can list these as changes anyway:

- the registry secret, because its value is hidden;
- `cooldownPeriod` (300) and `pollingInterval` (30), which the definition leaves at Azure's defaults;
- empty or read-only values, such as `imageType`, `exposedPort` and `ephemeralStorage`, and upper or lower case.

Answer `n` if it shows a change to the image, CPU, memory, volume, environment variables, port or allow rules.

**Idle by default:** deploying sets `minReplicas` to 0, so don't deploy during a burst. Start and stop a burst with
`az containerapp update`, as the runbook describes.

## Verify

```powershell
az containerapp show -g $rg -n pi-ollama-t4 --query "{state:properties.provisioningState,scale:properties.template.scale}" -o json
```

Expect `Succeeded`, `minReplicas` 0 and `maxReplicas` 1. Then, from a computer on the allow list, check the model. This
starts a GPU replica, which is billed until it scales back to zero:

```powershell
$fqdn = az containerapp show -g $rg -n pi-ollama-t4 --query properties.configuration.ingress.fqdn -o tsv
(Invoke-RestMethod "https://$fqdn/api/tags" -TimeoutSec 600).models | Select-Object name, digest
```

Compare the digest with the approved one in the runbook.
