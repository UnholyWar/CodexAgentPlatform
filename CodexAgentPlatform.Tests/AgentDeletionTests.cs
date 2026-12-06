using CodexAgentPlatform.Application;
using CodexAgentPlatform.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CodexAgentPlatform.Tests;

public sealed class AgentDeletionTests
{
    [Fact]
    public async Task DeletingAgentRemovesPrivateContextAndKeepsSharedHistory()
    {
        await using var storage = await TestStorage.CreateAsync();
        var agent = new Agent { Name = "Test agent", Title = "Test role" };
        var conversation = new Conversation { CoordinatorAgentId = agent.Id };
        var work = new WorkItem { AgentId = agent.Id, ConversationId = conversation.Id, CodexThreadId = "private-thread" };
        var run = new ChatRun { AgentId = agent.Id, ConversationId = conversation.Id, ThreadId = "private-thread",
            TurnId = "turn", Status = WorkStatus.Completed };
        var privateNote = new MemoryNote { AgentId = agent.Id };
        var projectNote = new MemoryNote { AgentId = agent.Id, ProjectId = "project" };
        var revision = new MemoryRevision
        {
            NoteId = privateNote.Id, Version = 1, Path = $"{privateNote.Id}-1-{Guid.NewGuid():N}.md"
        };
        var noteFile = MemoryStore.RevisionPath(storage.Paths, revision.Path);
        await File.WriteAllTextAsync(noteFile, "private context");
        await WorkspaceMemory.WriteAgentAsync(storage.Paths, agent, default);
        await using (var seed = storage.CreateDbContext())
        {
            seed.AddRange(agent, conversation, work, run, privateNote, projectNote, revision,
                new ConversationThread { AgentId = agent.Id, ConversationId = conversation.Id, CodexId = "private-thread" });
            await seed.SaveChangesAsync();
        }

        await using var db = storage.CreateDbContext();
        Assert.True(await AgentDeletion.DeleteAsync(db, storage.Paths, agent.Id, default));
        Assert.False(await db.Agents.AnyAsync(a => a.Id == agent.Id));
        Assert.False(await db.Threads.AnyAsync(t => t.AgentId == agent.Id));
        Assert.False(await db.Revisions.AnyAsync(r => r.NoteId == privateNote.Id));
        Assert.False(await db.Notes.AnyAsync(n => n.Id == privateNote.Id));
        Assert.True(await db.Notes.AnyAsync(n => n.Id == projectNote.Id));
        Assert.Null(await db.Conversations.Where(c => c.Id == conversation.Id).Select(c => c.CoordinatorAgentId).SingleAsync());
        Assert.Null(await db.Runs.Where(r => r.Id == run.Id).Select(r => r.ThreadId).SingleAsync());
        var savedWork = await db.Work.SingleAsync(w => w.Id == work.Id);
        Assert.Null(savedWork.CodexThreadId);
        Assert.Equal(WorkStatus.Cancelled, savedWork.Status);
        Assert.False(File.Exists(noteFile));
        Assert.False(File.Exists(Path.Combine(WorkspaceMemory.AgentDirectory(storage.Paths, agent.Id), "identity.md")));
    }

    [Fact]
    public async Task ActiveAgentCannotBeDeleted()
    {
        await using var storage = await TestStorage.CreateAsync();
        await using (var seed = storage.CreateDbContext())
        {
            seed.Runs.Add(new ChatRun { AgentId = "developer", ConversationId = "active-conversation", Status = WorkStatus.Running });
            await seed.SaveChangesAsync();
        }

        await using var db = storage.CreateDbContext();
        await Assert.ThrowsAsync<InvalidOperationException>(() => AgentDeletion.DeleteAsync(db, storage.Paths, "developer", default));
        Assert.True(await db.Agents.AnyAsync(a => a.Id == "developer"));
    }
}
