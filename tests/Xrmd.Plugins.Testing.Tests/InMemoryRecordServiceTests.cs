using FluentAssertions;
using Xrmd.Plugins;
using Xrmd.Plugins.Testing;

namespace Xrmd.Plugins.Testing.Tests;

public sealed class InMemoryRecordServiceTests
{
    private const int Unexpected = unchecked((int)0x80040216);
    private const int InvalidArgument = unchecked((int)0x80040203);
    private const int DoesNotExist = unchecked((int)0x80040217);
    private const int Duplicate = unchecked((int)0x80040237);

    private static readonly Guid ContactId = new("1c9a5a7e-52b4-4c1e-8f43-77a0d2a6c101");

    [Fact]
    public async Task Create_assigns_an_id_and_records_the_call()
    {
        var service = new InMemoryRecordService();
        var record = new Record("contact") { ["lastname"] = "Rowe" };

        var id = await service.CreateAsync(record);

        id.Should().NotBeEmpty();
        record.Id.Should().BeEmpty("the record passed in is not changed");
        service.Calls.Should().Equal(new RecordCall("Create", "contact", id));
        service.Get("contact", id)!["lastname"].Should().Be("Rowe");
        service.Get("contact", id)!.Id.Should().Be(id);

        var given = await service.CreateAsync(new Record("contact", ContactId));
        given.Should().Be(ContactId, "a given id is kept");
        service.Rows("contact").Select(r => r.Id).Should().Equal(id, ContactId);
    }

    [Fact]
    public async Task Stored_rows_are_copies_both_ways()
    {
        var service = new InMemoryRecordService();
        var parent = new RecordRef("account", Guid.NewGuid()) { Name = "Alder Works" };
        var bytes = new byte[] { 1, 2, 3 };
        var choices = new ChoiceList { new Choice(1) };
        var record = new Record("contact", ContactId) { ["lastname"] = "Rowe", ["parentcustomerid"] = parent, ["photo"] = bytes, ["tags"] = choices };

        await service.CreateAsync(record);
        record["lastname"] = "Changed after create";
        bytes[0] = 9;
        choices.Add(new Choice(2));

        var read = await service.RetrieveAsync("contact", ContactId, null);
        read["lastname"].Should().Be("Rowe");
        ((byte[])read["photo"]!).Should().Equal(1, 2, 3);
        ((ChoiceList)read["tags"]!).Should().Equal(new Choice(1));
        read["parentcustomerid"].Should().Be(parent).And.NotBeSameAs(parent);

        read["lastname"] = "Changed after retrieve";
        ((ChoiceList)read["tags"]!).Add(new Choice(3));
        service.Get("contact", ContactId)!["lastname"].Should().Be("Rowe");
        ((ChoiceList)service.Get("contact", ContactId)!["tags"]!).Should().Equal(new Choice(1));

        service.Get("contact", ContactId)!["lastname"] = "Changed through Get";
        service.Rows("contact").Single()["lastname"] = "Changed through Rows";
        (await service.QueryAsync(new Query("contact"))).Single()["lastname"] = "Changed through a query";
        service.Get("contact", ContactId)!["lastname"].Should().Be("Rowe");

        var seeded = new Record("account", parent.Id) { ["name"] = "Alder Works" };
        service.Seed(seeded);
        seeded["name"] = "Changed after seed";
        service.Get("account", parent.Id)!["name"].Should().Be("Alder Works");
        service.Calls.Select(c => c.Operation).Should().Equal("Create", "Retrieve", "Query");
    }

    [Fact]
    public async Task Create_of_an_existing_id_answers_the_server_code()
    {
        var service = new InMemoryRecordService();
        service.Seed(new Record("contact", ContactId) { ["lastname"] = "Rowe" });

        var act = () => service.CreateAsync(new Record("contact", ContactId) { ["lastname"] = "Other" });

        var thrown = (await act.Should().ThrowAsync<RecordServiceException>()).Which;
        thrown.ErrorCode.Should().Be(Duplicate);
        thrown.Message.Should().Be($"A record that has the attribute values contactid = {ContactId} already exists on entity 'contact'.");
        service.Get("contact", ContactId)!["lastname"].Should().Be("Rowe");
        service.Calls.Should().Equal(new RecordCall("Create", "contact", ContactId));
    }

    [Fact]
    public async Task Missing_rows_answer_the_server_code()
    {
        var service = new InMemoryRecordService();
        var text = $"contact With Id = {ContactId} Does Not Exist";

        foreach (var act in new Func<Task>[]
                 {
                     () => service.RetrieveAsync("contact", ContactId, null),
                     () => service.UpdateAsync(new Record("contact", ContactId) { ["lastname"] = "Rowe" }),
                     () => service.DeleteAsync("contact", ContactId),
                 })
        {
            var thrown = (await act.Should().ThrowAsync<RecordServiceException>()).Which;
            thrown.ErrorCode.Should().Be(DoesNotExist);
            thrown.Message.Should().Be(text);
        }

        var empty = (await service.Invoking(s => s.UpdateAsync(new Record("contact") { ["lastname"] = "Rowe" }))
            .Should().ThrowAsync<RecordServiceException>()).Which;
        empty.ErrorCode.Should().Be(InvalidArgument);
        empty.Message.Should().Be("Update of 'contact' requires the record id.");

        service.Rows("contact").Should().BeEmpty();
        service.Calls.Should().Equal(
            new RecordCall("Retrieve", "contact", ContactId), new RecordCall("Update", "contact", ContactId),
            new RecordCall("Delete", "contact", ContactId), new RecordCall("Update", "contact", Guid.Empty));
    }

    [Fact]
    public async Task Retrieve_returns_the_named_columns_that_hold_a_value()
    {
        var service = new InMemoryRecordService();
        service.Seed(new Record("contact", ContactId) { ["firstname"] = "Ada", ["lastname"] = "Rowe", ["fax"] = null });

        var some = await service.RetrieveAsync("contact", ContactId, ["lastname", "fax", "telephone1"]);
        var all = await service.RetrieveAsync("contact", ContactId, null);

        some.Id.Should().Be(ContactId);
        some.TableName.Should().Be("contact");
        some.Columns.Should().BeEquivalentTo(["contactid", "lastname"],
            "a column that holds no value is not returned and the primary key is, as on the server");
        some["contactid"].Should().Be(ContactId);
        some["lastname"].Should().Be("Rowe");
        all.Columns.Should().BeEquivalentTo("contactid", "firstname", "lastname");
        all["contactid"].Should().Be(ContactId);
        service.Get("contact", ContactId)!.Columns.Should().BeEquivalentTo(["firstname", "lastname"], "the stored row is unchanged");
    }

    [Fact]
    public async Task Update_merges_and_a_null_clears_the_column()
    {
        var service = new InMemoryRecordService();
        service.Seed(new Record("contact", ContactId) { ["firstname"] = "Ada", ["lastname"] = "Rowe", ["fax"] = "555-0100" });

        await service.UpdateAsync(new Record("contact", ContactId) { ["lastname"] = "Byron", ["fax"] = null });
        var read = await service.RetrieveAsync("contact", ContactId, ["fax"]);
        var found = await service.QueryAsync(new Query("contact") { Columns = ["lastname", "fax"] });

        var row = service.Get("contact", ContactId)!;
        row.Columns.Should().BeEquivalentTo("firstname", "lastname");
        row["firstname"].Should().Be("Ada");
        row["lastname"].Should().Be("Byron");
        row["fax"].Should().BeNull();
        read.Columns.Should().Equal("contactid");
        found.Single().Columns.Should().BeEquivalentTo("contactid", "lastname");
    }

    [Fact]
    public async Task Refused_value_fails_the_call()
    {
        var service = new InMemoryRecordService();

        var thrown = (await service.Invoking(s => s.CreateAsync(new Record("contact", ContactId) { ["numbers"] = new[] { 1, 2 } }))
            .Should().ThrowAsync<RecordServiceException>()).Which;

        thrown.ErrorCode.Should().Be(Unexpected);
        thrown.Message.Should().Be(
            "The value of 'numbers' has type System.Int32[], which a native plug-in cannot pass; use one of the types of Xrmd.Plugins.");
        service.Rows("contact").Should().BeEmpty();

        var input = new ParameterBag { ["list"] = new List<string>() };
        service.Handle("xm_Echo", bag => bag);
        var execute = (await service.Invoking(s => s.ExecuteAsync("xm_Echo", input)).Should().ThrowAsync<RecordServiceException>()).Which;
        execute.ErrorCode.Should().Be(Unexpected);
        execute.Message.Should().StartWith("The value of 'list' has type System.Collections.Generic.List`1[[System.String");
    }

    [Fact]
    public async Task Refusal_is_thrown_and_recorded()
    {
        var service = new InMemoryRecordService();
        service.Seed(new Record("contact", ContactId) { ["lastname"] = "Rowe" });
        var refusal = new RecordServiceException(unchecked((int)0x80040203), "The contact is locked for edits.");
        service.Refusal = call => call.Operation == "Update" ? refusal : null;

        var thrown = (await service.Invoking(s => s.UpdateAsync(new Record("contact", ContactId) { ["lastname"] = "Byron" }))
            .Should().ThrowAsync<RecordServiceException>()).Which;
        var read = await service.RetrieveAsync("contact", ContactId, null);

        thrown.Should().BeSameAs(refusal);
        read["lastname"].Should().Be("Rowe", "a refused call changes nothing");
        service.Calls.Should().Equal(new RecordCall("Update", "contact", ContactId), new RecordCall("Retrieve", "contact", ContactId));
    }

    [Fact]
    public async Task Associations_are_kept_and_duplicates_refused()
    {
        var service = new InMemoryRecordService();
        var account = new RecordRef("account", Guid.NewGuid());
        var first = new RecordRef("contact", Guid.NewGuid());
        var second = new RecordRef("contact", Guid.NewGuid());
        service.Seed(new Record("account", account.Id), new Record("contact", first.Id), new Record("contact", second.Id));

        await service.AssociateAsync(account, "xm_account_contact", [first, second]);
        var duplicate = (await service.Invoking(s => s.AssociateAsync(account, "xm_account_contact", [first]))
            .Should().ThrowAsync<RecordServiceException>()).Which;
        var reverse = (await service.Invoking(s => s.AssociateAsync(second, "xm_account_contact", [account]))
            .Should().ThrowAsync<RecordServiceException>()).Which;

        duplicate.ErrorCode.Should().Be(Duplicate);
        duplicate.Message.Should().Be("Cannot insert duplicate key.");
        reverse.ErrorCode.Should().Be(Duplicate, "a link of two tables is the same from either side");
        service.Associations.Should().Equal((account, "xm_account_contact", first), (account, "xm_account_contact", second));

        await service.DisassociateAsync(account, "xm_account_contact", [first]);
        await service.DisassociateAsync(account, "xm_account_contact", [first]);
        await service.DisassociateAsync(second, "xm_account_contact", [account]);

        service.Associations.Should().BeEmpty();
        service.Calls.Should().Equal(
            new RecordCall("Associate", "account", account.Id, "xm_account_contact"),
            new RecordCall("Associate", "account", account.Id, "xm_account_contact"),
            new RecordCall("Associate", "contact", second.Id, "xm_account_contact"),
            new RecordCall("Disassociate", "account", account.Id, "xm_account_contact"),
            new RecordCall("Disassociate", "account", account.Id, "xm_account_contact"),
            new RecordCall("Disassociate", "contact", second.Id, "xm_account_contact"));
    }

    [Fact]
    public async Task A_duplicate_in_one_call_links_nothing()
    {
        var service = new InMemoryRecordService();
        var account = new RecordRef("account", Guid.NewGuid());
        var contact = new RecordRef("contact", Guid.NewGuid());
        service.Seed(new Record("account", account.Id), new Record("contact", contact.Id));

        var thrown = (await service.Invoking(s => s.AssociateAsync(account, "xm_account_contact", [contact, contact]))
            .Should().ThrowAsync<RecordServiceException>()).Which;

        thrown.ErrorCode.Should().Be(Duplicate);
        service.Associations.Should().BeEmpty();
    }

    [Fact]
    public async Task Associate_and_disassociate_need_every_record()
    {
        var service = new InMemoryRecordService();
        var account = new RecordRef("account", Guid.NewGuid());
        var contact = new RecordRef("contact", Guid.NewGuid());
        var missingAccount = new RecordRef("account", Guid.NewGuid());
        var missingContact = new RecordRef("contact", Guid.NewGuid());
        service.Seed(new Record("account", account.Id), new Record("contact", contact.Id));

        foreach (var (act, missing) in new (Func<Task>, RecordRef)[]
                 {
                     (() => service.AssociateAsync(missingAccount, "xm_account_contact", [missingContact]), missingAccount),
                     (() => service.AssociateAsync(account, "xm_account_contact", [contact, missingContact]), missingContact),
                     (() => service.DisassociateAsync(missingAccount, "xm_account_contact", [contact]), missingAccount),
                     (() => service.DisassociateAsync(account, "xm_account_contact", [missingContact]), missingContact),
                 })
        {
            var thrown = (await act.Should().ThrowAsync<RecordServiceException>()).Which;
            thrown.ErrorCode.Should().Be(DoesNotExist);
            thrown.Message.Should().Be($"{missing.TableName} With Id = {missing.Id} Does Not Exist");
        }

        service.Associations.Should().BeEmpty("a call that fails links nothing");
        service.Calls.Should().HaveCount(4);
    }

    [Fact]
    public async Task Links_of_a_table_with_itself_have_a_direction()
    {
        var service = new InMemoryRecordService();
        var a = new RecordRef("account", Guid.NewGuid());
        var b = new RecordRef("account", Guid.NewGuid());
        service.Seed(new Record("account", a.Id), new Record("account", b.Id));

        await service.AssociateAsync(a, "xm_account_account", [b]);
        await service.AssociateAsync(b, "xm_account_account", [a]);
        var duplicate = (await service.Invoking(s => s.AssociateAsync(a, "xm_account_account", [b]))
            .Should().ThrowAsync<RecordServiceException>()).Which;

        duplicate.ErrorCode.Should().Be(Duplicate);
        service.Associations.Should().Equal((a, "xm_account_account", b), (b, "xm_account_account", a));

        await service.DisassociateAsync(b, "xm_account_account", [a]);

        service.Associations.Should().BeEmpty("a disassociate of a table with itself removes the link either way round");
    }

    [Fact]
    public async Task Execute_runs_the_handler_and_refuses_an_unknown_message()
    {
        var service = new InMemoryRecordService();
        ParameterBag? received = null;
        var input = new ParameterBag { ["Text"] = "hi" };
        service.Handle("xm_Echo", bag =>
        {
            received = bag;
            return new ParameterBag { ["Echo"] = "echo:" + bag["Text"] };
        }).Should().BeSameAs(service);

        var output = await service.ExecuteAsync("xm_Echo", input);
        var unknown = (await service.Invoking(s => s.ExecuteAsync("xm_Other", new ParameterBag()))
            .Should().ThrowAsync<NotSupportedException>()).Which;

        output.Should().Equal(new Dictionary<string, object?> { ["Echo"] = "echo:hi" });
        received.Should().Equal(input).And.NotBeSameAs(input);
        unknown.Message.Should().Be("No handler for the message 'xm_Other'; register one with Handle.");
        service.Calls.Should().Equal(new RecordCall("Execute", Message: "xm_Echo"), new RecordCall("Execute", Message: "xm_Other"));
    }

    [Fact]
    public async Task FetchXml_needs_a_handler()
    {
        var service = new InMemoryRecordService();
        const string fetch = "<fetch><entity name='contact' /></fetch>";

        var missing = (await service.Invoking(s => s.QueryAsync(fetch)).Should().ThrowAsync<NotSupportedException>()).Which;
        missing.Message.Should().Be("The in-memory record service does not run FetchXML; set FetchXmlHandler.");

        var answer = new RecordList { TableName = "contact" };
        answer.Add(new Record("contact", ContactId) { ["lastname"] = "Rowe" });
        string? asked = null;
        service.FetchXmlHandler = text =>
        {
            asked = text;
            return answer;
        };
        var result = await service.QueryAsync(fetch);

        asked.Should().Be(fetch);
        result.Should().NotBeSameAs(answer);
        result.TableName.Should().Be("contact");
        result.Single()["lastname"].Should().Be("Rowe");
        service.Calls.Should().Equal(new RecordCall("Query"), new RecordCall("Query"));
    }

    [Fact]
    public async Task Handlers_may_call_the_service()
    {
        var service = new InMemoryRecordService();
        service.Seed(new Record("contact", ContactId) { ["lastname"] = "Rowe" });
        service.Handle("xm_CountContacts", _ => new ParameterBag
        {
            ["Count"] = service.QueryAsync(new Query("contact")).GetAwaiter().GetResult().Count,
        });
        service.QueryHandler = query =>
        {
            if (query.Joins.Count == 0) return null;
            var answer = new RecordList { TableName = "contact" };
            answer.Add(service.RetrieveAsync("contact", ContactId, ["lastname"]).GetAwaiter().GetResult());
            return answer;
        };
        service.FetchXmlHandler = _ => service.QueryAsync(new Query("contact")).GetAwaiter().GetResult();
        var joined = new Query("contact");
        joined.Joins.Add(new Join("account", "parentcustomerid", "accountid"));

        // Each on a thread of its own, so that a handler stuck on its nested call fails the test instead of hanging it.
        var count = await Task.Run(() => service.ExecuteAsync("xm_CountContacts", new ParameterBag())).WaitAsync(TimeSpan.FromSeconds(10));
        var rows = await Task.Run(() => service.QueryAsync(joined)).WaitAsync(TimeSpan.FromSeconds(10));
        var fetched = await Task.Run(() => service.QueryAsync("<fetch />")).WaitAsync(TimeSpan.FromSeconds(10));

        count["Count"].Should().Be(1);
        rows.Single()["lastname"].Should().Be("Rowe");
        fetched.Single().Id.Should().Be(ContactId);
        service.Calls.Should().Equal(
            new RecordCall("Execute", Message: "xm_CountContacts"), new RecordCall("Query", "contact"),
            new RecordCall("Query", "contact"), new RecordCall("Retrieve", "contact", ContactId),
            new RecordCall("Query"), new RecordCall("Query", "contact"));
    }

    [Fact]
    public async Task Cancelled_token_records_nothing()
    {
        var service = new InMemoryRecordService();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        foreach (var act in new Func<Task>[]
                 {
                     () => service.CreateAsync(new Record("contact"), cancelled.Token),
                     () => service.RetrieveAsync("contact", ContactId, null, cancelled.Token),
                     () => service.UpdateAsync(new Record("contact", ContactId), cancelled.Token),
                     () => service.DeleteAsync("contact", ContactId, cancelled.Token),
                     () => service.AssociateAsync(new RecordRef("account", ContactId), "r", [], cancelled.Token),
                     () => service.DisassociateAsync(new RecordRef("account", ContactId), "r", [], cancelled.Token),
                     () => service.QueryAsync("<fetch />", cancelled.Token),
                     () => service.QueryAsync(new Query("contact"), cancelled.Token),
                     () => service.ExecuteAsync("xm_Echo", new ParameterBag(), cancelled.Token),
                 })
            await act.Should().ThrowAsync<OperationCanceledException>();

        service.Calls.Should().BeEmpty();
        service.Rows("contact").Should().BeEmpty();
    }

    [Fact]
    public async Task Calls_run_one_at_a_time()
    {
        var service = new InMemoryRecordService();
        using var firstEntered = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        var inside = 0;
        var most = 0;
        service.Refusal = call =>
        {
            var now = Interlocked.Increment(ref inside);
            most = Math.Max(most, now);
            if (call.Id == ContactId)
            {
                firstEntered.Set();
                releaseFirst.Wait(TimeSpan.FromSeconds(10));
            }

            Interlocked.Decrement(ref inside);
            return null;
        };

        // Dedicated threads: both calls block while they wait, which must not hold the pool's threads.
        var first = OnOwnThread(() => service.CreateAsync(new Record("contact", ContactId)));
        firstEntered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        var second = OnOwnThread(() => service.CreateAsync(new Record("contact", Guid.NewGuid())));
        await Task.Delay(200);

        service.Calls.Should().HaveCount(1, "the second call waits for the first");
        releaseFirst.Set();
        await Task.WhenAll(first, second);

        most.Should().Be(1);
        service.Calls.Should().HaveCount(2);
        service.Calls[0].Id.Should().Be(ContactId);
    }

    private static Task OnOwnThread(Func<Task> call) =>
        Task.Factory.StartNew(call, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
}
