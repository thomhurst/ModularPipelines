using Azure;
using Azure.Core;
using Azure.ResourceManager;
using Azure.ResourceManager.Authorization;
using Azure.ResourceManager.Authorization.Models;
using Azure.ResourceManager.ManagedServiceIdentities;
using ModularPipelines.Azure.Extensions;
using ModularPipelines.Azure.Scopes;

namespace ModularPipelines.Azure.Provisioning.Security;

public class AzureSecurityProvisioner : BaseAzureProvisioner
{
    public AzureSecurityProvisioner(ArmClient armClient) : base(armClient)
    {
    }

    public async Task<ArmOperation<UserAssignedIdentityResource>> UserAssignedIdentityAsync(AzureResourceIdentifier azureResourceIdentifier, UserAssignedIdentityData properties, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(azureResourceIdentifier);
        ArgumentNullException.ThrowIfNull(properties);
        ArgumentException.ThrowIfNullOrWhiteSpace(azureResourceIdentifier.ResourceName);

        return await GetResourceGroup(azureResourceIdentifier).GetUserAssignedIdentities()
            .CreateOrUpdateAsync(WaitUntil.Completed, azureResourceIdentifier.ResourceName, properties, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates or updates a role assignment at resource-group scope.
    /// </summary>
    /// <param name="azureResourceIdentifier">
    /// Supplies the subscription and resource group. <see cref="AzureResourceIdentifier.ResourceName"/> is the assignment GUID.
    /// </param>
    /// <param name="properties">The role assignment properties.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    public async Task<ArmOperation<RoleAssignmentResource>> RoleAssignmentAsync(AzureResourceIdentifier azureResourceIdentifier, RoleAssignmentCreateOrUpdateContent properties, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(azureResourceIdentifier);
        ArgumentNullException.ThrowIfNull(properties);

        if (!Guid.TryParse(azureResourceIdentifier.ResourceName, out var roleAssignmentName))
        {
            throw new ArgumentException("ResourceName must be the role assignment GUID. To assign a role on a resource, pass its ARM ID and a separate assignment GUID.", nameof(azureResourceIdentifier));
        }

        return await RoleAssignmentAsync(azureResourceIdentifier.ToResourceGroupIdentifier(), roleAssignmentName, properties, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Creates or updates a role assignment at the specified ARM scope.
    /// </summary>
    /// <param name="scope">The ARM ID of the scope where the role applies.</param>
    /// <param name="roleAssignmentName">The assignment GUID. Reuse it when updating the same assignment.</param>
    /// <param name="properties">The role assignment properties.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    public async Task<ArmOperation<RoleAssignmentResource>> RoleAssignmentAsync(ResourceIdentifier scope, Guid roleAssignmentName, RoleAssignmentCreateOrUpdateContent properties, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(properties);

        return await ArmClient.GetRoleAssignments(scope)
            .CreateOrUpdateAsync(WaitUntil.Completed, roleAssignmentName.ToString("D"), properties, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ArmOperation<RoleManagementPolicyAssignmentResource>> RoleManagementPolicyAssignmentAsync(AzureResourceIdentifier azureResourceIdentifier, RoleManagementPolicyAssignmentData properties, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(azureResourceIdentifier);
        ArgumentNullException.ThrowIfNull(properties);
        ArgumentException.ThrowIfNullOrWhiteSpace(azureResourceIdentifier.ResourceName);

        return await GetResourceGroup(azureResourceIdentifier).GetRoleManagementPolicyAssignments()
            .CreateOrUpdateAsync(WaitUntil.Completed, azureResourceIdentifier.ResourceName, properties, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ArmOperation<AuthorizationRoleDefinitionResource>> AuthorizationRoleDefinitionAsync(AzureScope scope, ResourceIdentifier roleDefinitionIdentifier, AuthorizationRoleDefinitionData properties, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(roleDefinitionIdentifier);
        ArgumentNullException.ThrowIfNull(properties);

        var scopeResourceIdentifier = await ArmClient.GetResourceIdentifierAsync(scope, cancellationToken).ConfigureAwait(false);

        return await ArmClient.GetAuthorizationRoleDefinitions(scopeResourceIdentifier)
            .CreateOrUpdateAsync(WaitUntil.Completed, roleDefinitionIdentifier, properties, cancellationToken).ConfigureAwait(false);
    }
}
