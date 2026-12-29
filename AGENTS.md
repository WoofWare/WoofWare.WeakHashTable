# Working on WoofWare.WeakHashTable

Keep regression cases in `WoofWare.WeakHashTable.Test`. In collection tests, take care that test helpers do not hold strong references to keys.

Run these checks from the repository root.

```sh
nix develop -c dotnet build
nix develop -c dotnet test
```
