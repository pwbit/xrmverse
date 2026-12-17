using System;
using System.Activities;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Workflow;

namespace Xrmd.TestWorkflowActivities
{
    /// <summary>
    /// Creates a task about an account through the activity's own organization service and returns its reference: the
    /// shape of a typical custom workflow activity (input arguments, a reference target, an output argument).
    /// </summary>
    public sealed class CreateTaskActivity : CodeActivity
    {
        [RequiredArgument]
        [Input("Subject")]
        public InArgument<string> Subject { get; set; }

        [Input("Account")]
        [ReferenceTarget("account")]
        public InArgument<EntityReference> Account { get; set; }

        [Output("Task")]
        [ReferenceTarget("task")]
        public OutArgument<EntityReference> TaskId { get; set; }

        protected override void Execute(CodeActivityContext executionContext)
        {
            var context = executionContext.GetExtension<IWorkflowContext>();
            var factory = executionContext.GetExtension<IOrganizationServiceFactory>();
            var tracing = executionContext.GetExtension<ITracingService>();
            var service = factory.CreateOrganizationService(context.UserId);

            var task = new Entity("task") { ["subject"] = Subject.Get(executionContext) };
            var account = Account.Get(executionContext);
            if (account != null) task["regardingobjectid"] = account;
            var id = service.Create(task);
            tracing?.Trace("Created task {0} at depth {1} in stage {2}.", id, context.Depth, context.StageName);
            TaskId.Set(executionContext, new EntityReference("task", id));
        }
    }

    /// <summary>
    /// Describes what the activity sees of its run (plan 2.14, Task 8b): the workflow context's depth, stage, primary record, message,
    /// mode and category, its user, and the user an organization service created with <c>null</c> acts as (<c>WhoAmI</c>).
    /// </summary>
    public sealed class DescribeContextActivity : CodeActivity
    {
        [Output("Description")]
        public OutArgument<string> Description { get; set; }

        protected override void Execute(CodeActivityContext executionContext)
        {
            var context = executionContext.GetExtension<IWorkflowContext>();
            var service = executionContext.GetExtension<IOrganizationServiceFactory>().CreateOrganizationService(null);
            var whoAmI = service.Execute(new OrganizationRequest("WhoAmI"));
            Description.Set(executionContext, string.Join(";",
                "depth=" + context.Depth,
                "stage=" + context.StageName,
                "entity=" + context.PrimaryEntityName,
                "id=" + context.PrimaryEntityId,
                "message=" + context.MessageName,
                "mode=" + context.Mode,
                "workflowmode=" + context.WorkflowMode,
                "category=" + context.WorkflowCategory,
                "user=" + context.UserId,
                "service=" + whoAmI.Results["UserId"],
                "parent=" + (context.ParentContext == null ? "null" : "set")));
        }
    }

    /// <summary>
    /// Fails as its input <c>Kind</c> says (plan 2.14, Task 8b fix round 1): <c>abort</c> throws an
    /// <see cref="InvalidPluginExecutionException"/> with <c>Message</c>; <c>crash</c> an <see cref="InvalidOperationException"/>;
    /// <c>swallow</c> creates a record of a table that does not exist, catches the fault and returns normally; <c>stop-succeeded</c>,
    /// <c>stop-canceled</c> and <c>stop-failed</c> throw a <see cref="StopWorkflowException"/> with that status and <c>Message</c>.
    /// </summary>
    public sealed class ThrowActivity : CodeActivity
    {
        [RequiredArgument]
        [Input("Kind")]
        public InArgument<string> Kind { get; set; }

        [Input("Message")]
        public InArgument<string> Message { get; set; }

        protected override void Execute(CodeActivityContext executionContext)
        {
            var message = Message.Get(executionContext);
            switch (Kind.Get(executionContext))
            {
                case "abort":
                    throw new InvalidPluginExecutionException(message);
                case "crash":
                    throw new InvalidOperationException(message);
                case "swallow":
                    var service = executionContext.GetExtension<IOrganizationServiceFactory>().CreateOrganizationService(null);
                    try
                    {
                        service.Create(new Entity("xrmd_nosuchtable"));
                    }
                    catch (System.ServiceModel.FaultException<OrganizationServiceFault>)
                    {
                        // Swallowed: the transaction is doomed all the same.
                    }
                    return;
                case "stop-succeeded":
                    throw new StopWorkflowException(XrmWorkflowCompletionStatus.Succeeded, message);
                case "stop-canceled":
                    throw new StopWorkflowException(XrmWorkflowCompletionStatus.Canceled, message);
                case "stop-failed":
                    throw new StopWorkflowException(XrmWorkflowCompletionStatus.Failed, message);
                default:
                    throw new ArgumentException("Unknown kind.");
            }
        }
    }

    /// <summary>Sleeps <c>Seconds</c> seconds, then creates a task "Slept" (which a timed-out run must never see).</summary>
    public sealed class SleepActivity : CodeActivity
    {
        [RequiredArgument]
        [Input("Seconds")]
        public InArgument<int> Seconds { get; set; }

        protected override void Execute(CodeActivityContext executionContext)
        {
            System.Threading.Thread.Sleep(Seconds.Get(executionContext) * 1000);
            var service = executionContext.GetExtension<IOrganizationServiceFactory>().CreateOrganizationService(null);
            service.Create(new Entity("task") { ["subject"] = "Slept" });
        }
    }

    /// <summary>
    /// Echoes an input of each kind (S.2h1d, Decision 14): each output is set from the input of the same kind, and a note on the
    /// primary record lists <c>Label</c>, the CLR type and value of each input as the activity sees it, and the keys and value types
    /// of the context's <c>InputParameters</c>, <c>OutputParameters</c>, <c>SharedVariables</c>, <c>PreEntityImages</c> and
    /// <c>PostEntityImages</c>, in the order the context gives them.
    /// </summary>
    public sealed class EchoTypesActivity : CodeActivity
    {
        [Input("Label")]
        public InArgument<string> Label { get; set; }

        [Input("Money")]
        public InArgument<Money> InMoney { get; set; }

        [Output("Money")]
        public OutArgument<Money> OutMoney { get; set; }

        [Input("Option")]
        public InArgument<OptionSetValue> InOption { get; set; }

        [Output("Option")]
        public OutArgument<OptionSetValue> OutOption { get; set; }

        [Input("Decimal")]
        public InArgument<decimal> InDecimal { get; set; }

        [Output("Decimal")]
        public OutArgument<decimal> OutDecimal { get; set; }

        [Input("Double")]
        public InArgument<double> InDouble { get; set; }

        [Output("Double")]
        public OutArgument<double> OutDouble { get; set; }

        [Input("Flag")]
        public InArgument<bool> InFlag { get; set; }

        [Output("Flag")]
        public OutArgument<bool> OutFlag { get; set; }

        [Input("Date")]
        public InArgument<DateTime> InDate { get; set; }

        [Output("Date")]
        public OutArgument<DateTime> OutDate { get; set; }

        [Input("Account")]
        [ReferenceTarget("account")]
        public InArgument<EntityReference> InAccount { get; set; }

        [Output("Account")]
        [ReferenceTarget("account")]
        public OutArgument<EntityReference> OutAccount { get; set; }

        [Input("Count")]
        public InArgument<int> InCount { get; set; }

        [Output("Count")]
        public OutArgument<int> OutCount { get; set; }

        [Input("Text")]
        public InArgument<string> InText { get; set; }

        [Output("Text")]
        public OutArgument<string> OutText { get; set; }

        protected override void Execute(CodeActivityContext executionContext)
        {
            var lines = new System.Collections.Generic.List<string> { "label=" + Label.Get(executionContext) };
            lines.Add(Describe("InMoney", InMoney.Get(executionContext)));
            lines.Add(Describe("InOption", InOption.Get(executionContext)));
            lines.Add(Describe("InDecimal", InDecimal.Get(executionContext)));
            lines.Add(Describe("InDouble", InDouble.Get(executionContext)));
            lines.Add(Describe("InFlag", InFlag.Get(executionContext)));
            lines.Add(Describe("InDate", InDate.Get(executionContext)));
            lines.Add(Describe("InAccount", InAccount.Get(executionContext)));
            lines.Add(Describe("InCount", InCount.Get(executionContext)));
            lines.Add(Describe("InText", InText.Get(executionContext)));

            var context = executionContext.GetExtension<IWorkflowContext>();
            lines.Add("InputParameters=" + Keys(context.InputParameters));
            lines.Add("OutputParameters=" + Keys(context.OutputParameters));
            lines.Add("SharedVariables=" + Keys(context.SharedVariables));
            lines.Add("PreEntityImages=" + Keys(context.PreEntityImages));
            lines.Add("PostEntityImages=" + Keys(context.PostEntityImages));

            OutMoney.Set(executionContext, InMoney.Get(executionContext));
            OutOption.Set(executionContext, InOption.Get(executionContext));
            OutDecimal.Set(executionContext, InDecimal.Get(executionContext));
            OutDouble.Set(executionContext, InDouble.Get(executionContext));
            OutFlag.Set(executionContext, InFlag.Get(executionContext));
            OutDate.Set(executionContext, InDate.Get(executionContext));
            OutAccount.Set(executionContext, InAccount.Get(executionContext));
            OutCount.Set(executionContext, InCount.Get(executionContext));
            OutText.Set(executionContext, InText.Get(executionContext));

            var service = executionContext.GetExtension<IOrganizationServiceFactory>().CreateOrganizationService(null);
            service.Create(new Entity("annotation")
            {
                ["subject"] = "Echo " + Label.Get(executionContext),
                ["notetext"] = string.Join("\n", lines),
                ["objectid"] = new EntityReference(context.PrimaryEntityName, context.PrimaryEntityId),
            });
        }

        private static string Describe(string name, object value)
        {
            if (value == null) return name + "=null";
            string text;
            if (value is Money money) text = money.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            else if (value is OptionSetValue option) text = option.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            else if (value is EntityReference reference) text = reference.LogicalName + " " + reference.Id;
            else if (value is DateTime date) text = date.ToString("o", System.Globalization.CultureInfo.InvariantCulture) + " " + date.Kind;
            else text = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
            return name + "=" + value.GetType().FullName + " " + text;
        }

        private static string Keys<T>(DataCollection<string, T> collection)
        {
            var keys = new System.Collections.Generic.List<string>();
            foreach (var pair in collection)
                keys.Add(pair.Key + ":" + (pair.Value == null ? "null" : pair.Value.GetType().FullName));
            return "[" + string.Join(", ", keys) + "]";
        }
    }

    /// <summary>
    /// A shared base class of activities: abstract, so not registrable itself, but followed as a base type
    /// (<c>DerivedActivity : ActivityBase : CodeActivity</c>).
    /// </summary>
    public abstract class ActivityBase : CodeActivity
    {
        [Output("Message")]
        public OutArgument<string> Message { get; set; }

        protected abstract string Compose(IWorkflowContext context);

        protected override void Execute(CodeActivityContext executionContext) =>
            Message.Set(executionContext, Compose(executionContext.GetExtension<IWorkflowContext>()));
    }

    /// <summary>An activity that derives from <see cref="CodeActivity"/> through <see cref="ActivityBase"/>.</summary>
    public sealed class DerivedActivity : ActivityBase
    {
        protected override string Compose(IWorkflowContext context) => "derived at depth " + context.Depth;
    }

    /// <summary>Not a workflow activity: a plain class of the same assembly (registration must refuse it).</summary>
    public sealed class NotAnActivity
    {
        public override string ToString() => "not an activity";
    }
}
