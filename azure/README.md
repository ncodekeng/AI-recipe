# Deploying PLATE to App Service

The package is one ZIP holding the .NET API with the frontend served from its `wwwroot`. Build it with
`scripts/package-azure.ps1`; it names the frontend bundle it produced, and the live page must serve that
same bundle afterwards or the deployment did not take.

## Secrets

Two settings are real credentials and are supplied as App Service settings or from Key Vault, never in the
package and never in a tracked file:

- `FoodAi__AzureOpenAI__ApiKey` — the ingredient scan and the cooking guide
- `RecipeCatalog__GoogleSearch__ApiKey` — Serper, the recipe discovery provider

`appsettings.json` ships with every key blank so a missing setting fails loudly rather than shipping a
value. Neither key may ever be given a `VITE_` name: that prefix compiles the value into the browser
bundle, where anyone can read it.

`azure/appsettings.staging.example.json` is the full settings list with those two left empty. Copy it,
fill the two values, and apply it with:

```
az webapp config appsettings set --name <app> --resource-group <rg> --settings "@azure/appsettings.production.json"
```

`azure/appsettings.production.example.json` is the older version of this file and is **out of date**: it
names `AzureWebSearch` as the recipe provider and has no Serper key at all. An App Service setting beats
`appsettings.json`, so applying it would switch a working instance back to the previous search provider.

Check any instance with:

```
pwsh scripts/verify-azure-settings.ps1 -AppName <app> -ResourceGroup <rg>
```

It reads only, never prints a key, and reports what is missing, what holds a placeholder and what must
stay off (provider caching, the prompt admin screen).

## Smoke test

```
pwsh scripts/staging-smoke-test.ps1 -BaseUrl https://<host>
```

Twenty-one checks over recipe search, show more, cook with what I have, the cooking guide and its access
rules, dietary restrictions and the usage allowance. Three flows it reports as **not covered**, rather
than passing them silently:

- the daily allowance refusal, which would spend the real allowance (`-IncludeQuotaExhaustion` to run it)
- saved recipes, and the trial and membership state, which live in the browser and the Base44 user
  record, not in this API. They need someone to open the deployed UI.

On a self-hosted host the page carries no Base44 `app_id`, so there is no Base44 login and saved recipes
are kept on the device. That is the app's existing fallback, not a fault of the deployment, but it does
mean account-synced saving cannot be tested from a plain staging URL.

## Rollback

Every package built is kept in `.artifacts/azure/` under the date it was built, which is what rollback
uses. **Before deploying, note the bundle name the live site currently serves** — view source on the
live page — so there is no doubt about what was replaced.

On Standard or better, deploy to a slot and swap; rolling back is swapping back, and no package is
rebuilt.

On Free or Basic there are no slots, so rollback is a redeploy of the previous package:

```
az webapp deploy --name <app> --resource-group <rg> --src-path .artifacts/azure/<previous>.zip --type zip --clean true --restart true
```

Then confirm the live page serves that package's bundle again, and run the smoke test. Keep the previous
ZIP until the new one has been exercised; a rollback with no package to roll back to is a rebuild under
pressure.

## What a deployment does not change

Nothing in the package carries a credential, and nothing in it is specific to one host: the frontend
resolves the API from the host that served it, so an App Service host — production, staging app or slot —
is answered by the very API it was deployed with. A build cannot be redirected with a `VITE_` setting,
because `import.meta.env` is empty in a built bundle.
