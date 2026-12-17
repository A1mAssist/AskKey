using System.Text.Json;
using AskKey.Broker.Protocol;
using AskKey.Broker.Runtime;
using AskKey.Broker.Transport;

namespace AskKey.Broker.Tests;

public sealed class BrokerDeclarationBoundaryTests
{
    [Theory]
    [InlineData("Codex\u00AD")]
    [InlineData("Co\u200Bdex")]
    [InlineData("Codex\u200D")]
    [InlineData("\u202Eexe.safe")]
    [InlineData("\u2066Codex\u2069")]
    [InlineData("\uFEFFCodex")]
    [InlineData("\U000E0001Codex")]
    [InlineData("Codex\U000E0061")]
    [InlineData("first\u2028second")]
    [InlineData("\u2028Codex")]
    [InlineData("Codex\u2029")]
    [InlineData("\u2029")]
    [InlineData("\nCodex")]
    [InlineData("Codex\t")]
    public void HiddenAndMultilineDeclarationsFailBeforeRuntimeOrWriteProviders(string declaration)
    {
        var resolverCalls = 0;
        var runtime = new BrokerTextRuntime((_, _) =>
        {
            resolverCalls++;
            throw new InvalidOperationException("invalid declaration reached credentials");
        });
        var handler = new BrokerRequestHandler(_ => [], (_, _) => null,
            submitTextWrite: (_, _) => throw new InvalidOperationException("invalid declaration reached writes"));
        Assert.False(BrokerTextRunRequest.ValidDeclaration(declaration));

        foreach (var nameField in new[] { true, false })
        {
            var callerName = nameField ? declaration : "Codex";
            var callerPurpose = nameField ? "deploy" : declaration;
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                operationID = "declarations",
                command = new[] { "cmd.exe" },
                credentialNames = new[] { "TOKEN" },
                callerName,
                callerPurpose,
            }));
            var request = BrokerJson.DecodeTextRunRequest(document.RootElement);
            Assert.False(request.DeclarationsAreValid);
            using var channel = BrokerRuntimeChannel.CreateCaller();
            Assert.Equal(BrokerTextRuntimeError.InvalidRequest,
                Assert.Throws<BrokerTextRuntimeException>(() => runtime.Run(request, channel)).Error);

            foreach (var action in new[]
            {
                AgentTextWriteAction.Create("synthetic", "value"),
                AgentTextWriteAction.Organize([BrokerOrganizationOperation.CreateGroup("synthetic")]),
            })
            {
                Assert.Equal(BrokerResponse.Failure(BrokerErrorCode.InvalidRequest), handler.Handle(new BrokerRequest
                {
                    Version = BrokerProtocolVersion.Current,
                    Method = "credential.write.request",
                    TextWrite = new AgentTextWriteRequest("declarations", action, callerName, callerPurpose),
                }));
            }
        }
        Assert.Equal(0, resolverCalls);
    }

    [Theory]
    [InlineData("Codex: deploy v0.8")]
    [InlineData("部署状态 🚀")]
    [InlineData("Release \u2764\uFE0F")]
    [InlineData("漢\U000E0100")]
    [InlineData("Cafe\u0301")]
    [InlineData("  ordinary text  ")]
    [InlineData("\u3000Codex\u3000")]
    public void OrdinaryTextEmojiAndVariationSelectorsRemainValid(string declaration)
    {
        Assert.True(BrokerTextRunRequest.ValidDeclaration(declaration));
        var request = new BrokerTextRunRequest("declarations", ["cmd.exe"], ["TOKEN"],
            callerName: declaration, callerPurpose: declaration);
        Assert.True(request.DeclarationsAreValid);
        Assert.Equal(declaration.Trim(), request.CallerName);
        Assert.Equal(declaration.Trim(), request.CallerPurpose);
        using var document = JsonDocument.Parse(BrokerJson.EncodeTextRunRequest(request).ToJsonString());
        Assert.Equal(request, BrokerJson.DecodeTextRunRequest(document.RootElement));
        Assert.True(new AgentTextWriteRequest("declarations",
            AgentTextWriteAction.Create("synthetic", "value"), declaration, declaration).IsBounded);
    }
}
