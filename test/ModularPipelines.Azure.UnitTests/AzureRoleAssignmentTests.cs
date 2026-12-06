using System.Net;
using System.Net.Http.Json;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.ResourceManager;
using Azure.ResourceManager.Authorization.Models;
using ModularPipelines.Azure.Provisioning.Security;
using ModularPipelines.Azure.Scopes;

namespace ModularPipelines.Azure.UnitTests;

public class AzureRoleAssignmentTests
{
    private const string SubscriptionId = "00000000-0000-0000-0000-000000000001";
    private const string ResourceGroupName = "test-group";
    private const string GroupScope = $"/subscriptions/{SubscriptionId}/resourceGroups/{ResourceGroupName}";
    private const string StorageScope = $"{GroupScope}/providers/Microsoft.Storage/storageAccounts/storageaccount";
    private const string RoleDefinition = $"/subscriptions/{SubscriptionId}/providers/Microsoft.Authorization/roleDefinitions/b7e6dc6d-f1e8-4753-8033-0f276bb0955b";
    private const string Principal = "00000000-0000-0000-0000-000000000002";
    private static readonly Guid AssignmentName = Guid.Parse("00000000-0000-0000-0000-000000000003");

    [Test]
    [Arguments(StorageScope)]
    [Arguments($"{StorageScope}/blobServices/default/containers/example")]
    public async Task Uses_Full_Arm_Scope_And_Separate_Assignment_Name(string scope)
    {
        using var handler = new AssignmentHandler(scope);
        using var httpClient = new HttpClient(handler);
        var provisioner = CreateProvisioner(httpClient);

        var result = await provisioner.RoleAssignmentAsync(new ResourceIdentifier(scope), AssignmentName, CreateProperties());

        await Assert.That(handler.RequestMethod).IsEqualTo(HttpMethod.Put);
        await Assert.That(handler.RequestPath).IsEqualTo(handler.AssignmentId);
        await Assert.That(result.Value.Id.ToString()).IsEqualTo(handler.AssignmentId);
    }

    [Test]
    public async Task Existing_Overload_Accepts_An_Assignment_Guid_At_Resource_Group_Scope()
    {
        using var handler = new AssignmentHandler(GroupScope);
        using var httpClient = new HttpClient(handler);
        var provisioner = CreateProvisioner(httpClient);
        var identifier = new AzureResourceIdentifier(SubscriptionId, ResourceGroupName, "Microsoft.Authorization/roleAssignments", AssignmentName.ToString("D"));

        var result = await provisioner.RoleAssignmentAsync(identifier, CreateProperties());

        await Assert.That(handler.RequestPath).IsEqualTo(handler.AssignmentId);
        await Assert.That(result.Value.Id.ToString()).IsEqualTo(handler.AssignmentId);
    }

    [Test]
    public async Task Resource_Group_Overload_Rejects_A_Resource_Name()
    {
        using var handler = new AssignmentHandler(GroupScope);
        using var httpClient = new HttpClient(handler);
        var provisioner = CreateProvisioner(httpClient);
        var storageAccount = new AzureResourceIdentifier(SubscriptionId, ResourceGroupName, "Microsoft.Storage/storageAccounts", "storageaccount");

        var exception = await Assert.That(async () => { await provisioner.RoleAssignmentAsync(storageAccount, CreateProperties()); })
            .Throws<ArgumentException>();

        await Assert.That(exception!.ParamName).IsEqualTo("azureResourceIdentifier");
        await Assert.That(handler.RequestPath).IsNull();
    }

    private static AzureSecurityProvisioner CreateProvisioner(HttpClient httpClient) =>
        new(new ArmClient(new TestCredential(), SubscriptionId, new ArmClientOptions { Transport = new HttpClientTransport(httpClient) }));

    private static RoleAssignmentCreateOrUpdateContent CreateProperties() => new(new ResourceIdentifier(RoleDefinition), Guid.Parse(Principal));

    private sealed class TestCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("fake-token", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class AssignmentHandler(string scope) : HttpMessageHandler
    {
        public string AssignmentId { get; } = $"{scope}/providers/Microsoft.Authorization/roleAssignments/{AssignmentName:D}";

        public HttpMethod? RequestMethod { get; private set; }

        public string? RequestPath { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestMethod = request.Method;
            RequestPath = request.RequestUri!.AbsolutePath;

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = JsonContent.Create(new
                {
                    id = AssignmentId,
                    name = AssignmentName,
                    type = "Microsoft.Authorization/roleAssignments",
                    properties = new { scope, roleDefinitionId = RoleDefinition, principalId = Principal },
                }),
            });
        }
    }
}