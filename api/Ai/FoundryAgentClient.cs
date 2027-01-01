#pragma warning disable OPENAI001, AAIP002 // These SDK types are marked as subject to change.
using System.ClientModel;
using System.Text.Json.Nodes;
using Azure.AI.Extensions.OpenAI;
using Azure.AI.Projects;
using Azure.AI.Projects.Agents;
using Azure.Core;
using Azure.Identity;
using OpenAI.Responses;

namespace Splitter.Api.Ai;

/// <summary>Talks to the prompt agent stored in Microsoft Foundry.</summary>
public sealed class FoundryAgentClient
{
    private readonly AIProjectClient? _project;
    private readonly string _agentName;
    private readonly string _modelDeployment;

    public FoundryAgentClient(IConfiguration configuration)
        : this(configuration, CreateProject(configuration["Foundry:ProjectEndpoint"]))
    {
    }

    public FoundryAgentClient(IConfiguration configuration, AIProjectClient? project)
    {
        _project = project;
        _agentName = configuration["Foundry:AgentName"] ?? "splitter-expense-assistant";
        _modelDeployment = configuration["Foundry:ModelDeployment"] ?? string.Empty;
        MonthlyQuestionLimit = configuration.GetValue("Foundry:MonthlyQuestionLimit", 300);
    }

    /// <summary>False until a project endpoint is set, which keeps the chatbot on Groq.</summary>
    public bool IsConfigured => _project is not null;

    public int MonthlyQuestionLimit { get; }

    /// <summary>
    /// Runs one question through the agent. Foundry only asks for tools; <paramref name="runTool"/>
    /// runs them here. Returns null if the agent is still asking for tools after the last round.
    /// </summary>
    public async Task<string?> AskAsync(
        string input,
        int maxToolRounds,
        Func<string, string, Task<string>> runTool,
        CancellationToken cancellationToken)
    {
        var responses = Project.ProjectOpenAIClient.GetProjectResponsesClientForAgent(
            new AgentReference(_agentName, null));
        List<ResponseItem> items = [ResponseItem.CreateUserMessageItem(input)];
        string? previousResponseId = null;

        for (var round = 0; round < maxToolRounds; round++)
        {
            var options = new CreateResponseOptions { PreviousResponseId = previousResponseId };
            foreach (var item in items)
            {
                options.InputItems.Add(item);
            }

            ResponseResult response = await responses.CreateResponseAsync(options, cancellationToken);
            if (response.Status is not null && response.Status != ResponseStatus.Completed)
            {
                throw new InvalidOperationException(
                    $"Foundry response ended as {response.Status}: {response.Error?.Message}");
            }

            var calls = response.OutputItems.OfType<FunctionCallResponseItem>().ToList();
            if (calls.Count == 0)
            {
                return response.GetOutputText()?.Trim() ?? string.Empty;
            }

            previousResponseId = response.Id;
            items = [];
            foreach (var call in calls)
            {
                var result = await runTool(call.FunctionName, call.FunctionArguments.ToString());
                items.Add(ResponseItem.CreateFunctionCallOutputItem(call.CallId, result));
            }
        }

        return null;
    }

    /// <summary>Saves the instructions and tool list to Foundry as a new version of the agent.</summary>
    public async Task<string> PublishAgentAsync(string instructions, JsonArray tools, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_modelDeployment))
        {
            throw new InvalidOperationException("Foundry:ModelDeployment is required.");
        }

        var definition = new DeclarativeAgentDefinition(_modelDeployment) { Instructions = instructions };
        foreach (var tool in tools)
        {
            var function = tool!["function"]!;
            definition.Tools.Add(ResponseTool.CreateFunctionTool(
                functionName: function["name"]!.GetValue<string>(),
                functionParameters: BinaryData.FromString(function["parameters"]!.ToJsonString()),
                strictModeEnabled: false,
                functionDescription: function["description"]!.GetValue<string>()));
        }

        ProjectsAgentVersion version = await Project.AgentAdministrationClient.CreateAgentVersionAsync(
            _agentName,
            new ProjectsAgentVersionCreationOptions(definition),
            cancellationToken: cancellationToken);
        return $"{version.Name} version {version.Version}";
    }

    private AIProjectClient Project => _project
        ?? throw new InvalidOperationException("Foundry:ProjectEndpoint is required.");

    private static AIProjectClient? CreateProject(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return null;
        }

        // Servers sign in with AZURE_TENANT_ID, AZURE_CLIENT_ID and AZURE_CLIENT_SECRET;
        // a developer's computer uses `az login`.
        TokenCredential credential = new ChainedTokenCredential(
            new EnvironmentCredential(),
            new AzureCliCredential());
        return new AIProjectClient(new Uri(endpoint), credential);
    }
}
