using FluentAssertions;
using Xrmd.Plugins;

namespace Xrmd.Plugins.Tests;

public sealed class PluginContextTests
{
    private sealed class NoRecords : IRecordService
    {
        public Task<Guid> CreateAsync(Record record, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Record> RetrieveAsync(string tableName, Guid id, IEnumerable<string>? columns, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAsync(Record record, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string tableName, Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AssociateAsync(RecordRef record, string relationship, IEnumerable<RecordRef> related, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DisassociateAsync(RecordRef record, string relationship, IEnumerable<RecordRef> related, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RecordList> QueryAsync(string fetchXml, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RecordList> QueryAsync(Query query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ParameterBag> ExecuteAsync(string message, ParameterBag input, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class ListLog : IPluginLog
    {
        public List<string> Lines { get; } = new();
        public void Write(string message) => Lines.Add(message);
    }

    private sealed class UppercaseName : IXrmPlugin
    {
        public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
        {
            if (context.Target is { } target && target["name"] is string name)
                target["name"] = name.ToUpperInvariant();
            context.Output["seen"] = context.Stage;
            context.Log.Write($"{context.Message} at depth {context.Depth}");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_plugin_reads_and_writes_the_context_it_is_lent()
    {
        var target = new Record("account", Guid.NewGuid()) { ["name"] = "contoso traders" };
        var input = new ParameterBag { ["Target"] = target };
        var log = new ListLog();
        var records = new NoRecords();
        var context = new PluginContext
        {
            Message = "Create",
            Stage = PipelineStage.PreOperation,
            IsAsynchronous = false,
            TableName = "account",
            RecordId = target.Id,
            Target = target,
            TargetRef = null,
            PreImages = new Dictionary<string, Record>(),
            PostImages = new Dictionary<string, Record>(),
            Input = input,
            Output = new ParameterBag(),
            Shared = new ParameterBag(),
            Caller = new CallerInfo(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "org"),
            Depth = 1,
            CorrelationId = Guid.NewGuid(),
            Configuration = "{}",
            SecureConfiguration = null,
            Records = records,
            RecordsAsSystem = records,
            Log = log,
        };

        await new UppercaseName().ExecuteAsync(context, CancellationToken.None);

        target["name"].Should().Be("CONTOSO TRADERS");
        context.Output["seen"].Should().Be(PipelineStage.PreOperation);
        log.Lines.Should().Equal("Create at depth 1");
    }

    [Fact]
    public void Lists_and_values_carry_what_they_are_given()
    {
        var list = new RecordList { TableName = "contact", MoreRecords = true, PagingCookie = "cookie" };
        list.Add(new Record("contact"));

        list.Should().ContainSingle();
        list.TableName.Should().Be("contact");
        list.MoreRecords.Should().BeTrue();
        list.PagingCookie.Should().Be("cookie");
        new RecordRef("contact", Guid.Empty) { Name = "Ada" }.Name.Should().Be("Ada");
        new ChoiceList { new Choice(1), new Choice(2) }.Should().Equal(new Choice(1), new Choice(2));
        new RecordRefList { new RecordRef("account", Guid.Empty) }.Should().ContainSingle();
        new AliasedValue("account", "name", "x").Value.Should().Be("x");
        new Money(1.5m).Value.Should().Be(1.5m);
    }
}
