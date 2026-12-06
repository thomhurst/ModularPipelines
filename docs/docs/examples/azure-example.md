---
title: Azure Resource Provisioning Example
---

# Azure Resource Provisioning Example

So for example, we want to provision some Azure services like this:

- A user assigned identity
- A blob storage account that can only be accessed via the user assigned identity we created
- A blob storage container under that account
- An azure function, with our user assigned identity being used for its identity, meaning it would have access to the blob storage

Install the Azure integration and register an ARM client before adding the modules. The
provisioners need the client, and the default registration does not supply one:

```powershell
dotnet add package ModularPipelines.Azure
dotnet add package Azure.Identity
```

```csharp
using Azure.Identity;
using ModularPipelines;
using ModularPipelines.Azure.Extensions;

var builder = Pipeline.CreateBuilder(args);
builder.Services.AddAzureArmClient(new DefaultAzureCredential());
```

The modules below need `using ModularPipelines.Context;` and `using ModularPipelines.Azure.Scopes;`,
plus the relevant `Azure.ResourceManager.*` namespaces. They would look like this:

## Managed User Assigned Identity

```csharp
public class ProvisionUserAssignedIdentityModule : Module<UserAssignedIdentityResource>
{
    protected override async Task<UserAssignedIdentityResource> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        var userAssignedIdentityProvisionResponse = await context.Tools.Azure.Provisioner.Security.UserAssignedIdentityAsync(
            new AzureResourceIdentifier("MySubscription", "MyResourceGroup", "Microsoft.ManagedIdentity/userAssignedIdentities", "MyUserIdentity"),
            new UserAssignedIdentityData(AzureLocation.UKSouth),
            cancellationToken
        );

        return userAssignedIdentityProvisionResponse.Value;
    }
}
```

## Blob Storage Account

```csharp
public class ProvisionBlobStorageAccountModule : Module<StorageAccountResource>
{
    protected override async Task<StorageAccountResource> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        var blobStorageAccountProvisionResponse = await context.Tools.Azure.Provisioner.Storage.StorageAccountAsync(
            new AzureResourceIdentifier("MySubscription", "MyResourceGroup", "Microsoft.Storage/storageAccounts", "MyStorage"),
            new StorageAccountCreateOrUpdateContent(new StorageSku(StorageSkuName.StandardGrs), StorageKind.BlobStorage, AzureLocation.UKSouth),
            cancellationToken
        );

        return blobStorageAccountProvisionResponse.Value;
    }
}
```

## Blob Storage Container

```csharp
[DependsOn<ProvisionBlobStorageAccountModule>]
public class ProvisionBlobStorageContainerModule : Module<BlobContainerResource>
{
    protected override async Task<BlobContainerResource> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        var blobStorageAccount = await context.GetModule<ProvisionBlobStorageAccountModule>();

        var blobContainerProvisionResponse = await context.Tools.Azure.Provisioner.Storage.BlobContainerAsync(
            blobStorageAccount.Value.Id,
            "MyContainer",
            new BlobContainerData(),
            cancellationToken
        );

        return blobContainerProvisionResponse.Value;
    }
}
```

## Blob Storage Access via User Identity

Use the [Storage Blob Data Owner built-in role](https://learn.microsoft.com/en-us/azure/role-based-access-control/built-in-roles/storage#storage-blob-data-owner) from the storage account's subscription.
Pass the storage account's ARM ID as the assignment scope. Azure also requires a GUID for the role assignment name. This example derives the GUID from the scope, principal, and role so repeated runs address the same assignment.

```csharp
using System.Security.Cryptography;
using System.Text;

[DependsOn<ProvisionBlobStorageAccountModule>]
[DependsOn<ProvisionUserAssignedIdentityModule>]
public class AssignAccessToBlobStorageModule : Module<RoleAssignmentResource>
{
    protected override async Task<RoleAssignmentResource> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        var userAssignedIdentity = await context.GetModule<ProvisionUserAssignedIdentityModule>();

        var storageAccount = await context.GetModule<ProvisionBlobStorageAccountModule>();

        var scope = storageAccount.Value.Id;
        var principalId = userAssignedIdentity.Value.Data.PrincipalId!.Value;
        var blobStorageOwnerRoleDefinitionId = new Azure.Core.ResourceIdentifier(
            $"/subscriptions/{scope.SubscriptionId}/providers/Microsoft.Authorization/roleDefinitions/b7e6dc6d-f1e8-4753-8033-0f276bb0955b");
        var assignmentKey = $"{scope}|{principalId:D}|{blobStorageOwnerRoleDefinitionId}".ToLowerInvariant();
        var assignmentName = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(assignmentKey)).AsSpan(0, 16));

        var roleAssignmentResource = await context.Tools.Azure.Provisioner.Security.RoleAssignmentAsync(
            scope,
            assignmentName,
            new RoleAssignmentCreateOrUpdateContent(blobStorageOwnerRoleDefinitionId, principalId),
            cancellationToken
        );

        return roleAssignmentResource.Value;
    }
}
```

## Azure Function

The Function waits for the blob-access role assignment to succeed before provisioning. Azure RBAC changes can still take time to propagate after the assignment is created.

```csharp
[DependsOn<ProvisionUserAssignedIdentityModule>]
[DependsOn<ProvisionBlobStorageAccountModule>]
[DependsOn<ProvisionBlobStorageContainerModule>]
[DependsOn<AssignAccessToBlobStorageModule>]
public class ProvisionAzureFunction : Module<WebSiteResource>
{
    protected override async Task<WebSiteResource> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        var userAssignedIdentity = await context.GetModule<ProvisionUserAssignedIdentityModule>();

        var storageAccount = await context.GetModule<ProvisionBlobStorageAccountModule>();
        var blobContainer = await context.GetModule<ProvisionBlobStorageContainerModule>();

        var functionProvisionResponse = await context.Tools.Azure.Provisioner.Compute.WebSiteAsync(
            new AzureResourceIdentifier("MySubscription", "MyResourceGroup", "Microsoft.Web/sites", "MyFunction"),
            new WebSiteData(AzureLocation.UKSouth)
            {
                Identity = new ManagedServiceIdentity(ManagedServiceIdentityType.UserAssigned)
                {
                    UserAssignedIdentities = { { userAssignedIdentity.Value.Id, new UserAssignedIdentity() } }
                },
                SiteConfig = new SiteConfigProperties
                {
                    AppSettings = new List<AppServiceNameValuePair>
                    {
                        new()
                        {
                            Name = "BlobStorageConnectionString",
                            Value = storageAccount.Value.Data.PrimaryEndpoints.BlobUri.AbsoluteUri
                        },
                        new()
                        {
                            Name = "BlobContainerName",
                            Value = blobContainer.Value.Data.Name
                        }
                    }
                }
                // ... Other properties
            },
            cancellationToken
        );

        return functionProvisionResponse.Value;
    }
}
```

So we can clearly see what depends on what. 

Every module is isolated. 

Every module will automatically run in parallel unless it is dependent on another module.

A module with a dependency can retrieve the data from another module.
