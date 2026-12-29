// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;

namespace Tests.Managers;

public sealed class RecurringWorkflowTemplateTests : TestBase
{
    [Fact]
    public void should_round_trip_a_chain_as_deep_as_a_workflow_may_be()
    {
        var step = new RecurringWorkflowTemplateStep { Function = "leaf", ContractVersion = "1" };

        for (var depth = 1; depth < JobWorkflow.MaxStructuralDepth; depth++)
        {
            step = new RecurringWorkflowTemplateStep
            {
                Function = "step",
                ContractVersion = "1",
                Children = [step],
            };
        }

        var template = new RecurringWorkflowTemplate { Root = step };

        var restored = RecurringWorkflowTemplate.Deserialize(template.Serialize());

        restored.ComputeHash().Should().Be(template.ComputeHash());
    }
}
