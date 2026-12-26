# Windows x64 packaging

Run the script from a trusted Windows checkout after building and testing the solution. Install Git and the .NET 8 SDK. Choose a fresh destination for each build. Existing release files are never replaced.

For a local unsigned build, explicitly opt in.

```powershell
.\scripts\Publish-Rovia.ps1 -OutputDirectory .\publish\check -AllowUnsigned
```

For a signed build, use a trusted code-signing certificate with a private key in the current user's personal certificate store. Pass its thumbprint and optionally the issuer's timestamp URL.

```powershell
.\scripts\Publish-Rovia.ps1 -OutputDirectory .\publish\signed -CertificateThumbprint $thumbprint -TimestampServer $timestampUrl
```

The script publishes self-contained Windows x64 binaries to a fresh staging directory. It packages runtime files, tracked documentation and a Chinese quick start. It excludes PDBs and rejects unexpected file types. In signed mode it signs and verifies Rovia.Desktop.exe and both rovia.exe files. Third-party binaries and the ZIP are outside that signing scope. Dependencies, certificate verification and timestamping can require network access.

Every archive entry is extracted and compared to its staged SHA-256. Both packaged CLIs run local runtime-info, capabilities, workloads and receipts checks with isolated data directories. These checks do not connect to a proxy or launch the GUI.

The current build produces Rovia-win-x64-R15.3.1.zip and a .zip.sha256 sidecar. The filename and quick start use the version prefix from Directory.Build.props. Packaging checks the desktop assembly and both CLI copies against that version. Compare the hash with an independently trusted value before running the package. A matching sidecar alone does not authenticate the publisher.

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath .\Rovia-win-x64-R15.3.1.zip
```
