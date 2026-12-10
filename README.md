# Inventory Manager

A Windows desktop app for tracking devices, accessories, phones, and assignments. It combines Active Directory and Microsoft 365 administration with HappyFox ticket workflows.

- Track transfers, disabled devices, loaners, repairs, and linked tickets.
- Run onboarding, offboarding, account restoration, and directory audits with review and audit history.
- Create and update HappyFox tickets, assign technicians, change status, and post replies or private notes. Repair comments can post independently of closure.

## Build and test

Use Windows with the .NET 8 SDK and Windows Desktop Runtime. Open InventoryManager.sln in Visual Studio 2022, or run these commands from the repository root.

    dotnet build InventoryManager.sln -c Release
    dotnet test InventoryManager.sln -c Release

## Deployment

The source uses fictional deployment examples and synthetic fixtures. Configure your own directory domain, organizational units, operator permissions, storage, and integration endpoints before connecting it to an environment.

PowerShell helpers are distributed as unsigned source. To deploy signed workflows, supply your own code-signing certificate, update the public certificate and pinned fingerprints, and sign the scripts and ClickOnce manifests. The bundled example certificate has no distributed private key. Keep deployment credentials and environment settings outside the public repository.

See the [User guide](docs/UserGuide.md) for a workflow overview.
