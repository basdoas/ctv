namespace Ctv;

/// <summary>Built-in native tool schemas. MCP calls use one generic, schema-validating entry point.</summary>
public static class AgentToolCatalog
{
    public static IReadOnlyList<AgentToolDefinition> Create() => new[]
    {
        Tool("bash", "Run a shell command in the current workspace. Approval policy applies.",
            """{"command":{"type":"string","description":"Command to execute"}}""", "command"),
        Tool("read_file", "Read a UTF-8 text file within the workspace or a trusted folder.",
            """{"path":{"type":"string"}}""", "path"),
        Tool("write_file", "Create or replace a text file within the workspace or a trusted folder.",
            """{"path":{"type":"string"},"content":{"type":"string"}}""", "path", "content"),
        Tool("edit_file", "Replace the first exact occurrence of old text in a file.",
            """{"path":{"type":"string"},"old":{"type":"string"},"new":{"type":"string"}}""", "path", "old", "new"),
        Tool("list_dir", "List files and directories without modifying them.",
            """{"path":{"type":"string","default":"."}}"""),
        Tool("grep", "Search text files for a literal, case-insensitive pattern.",
            """{"path":{"type":"string","default":"."},"pattern":{"type":"string"}}""", "pattern"),
        Tool("glob", "Find files matching a glob pattern such as **/*.cs.",
            """{"path":{"type":"string","default":"."},"pattern":{"type":"string"}}""", "pattern"),
        Tool("remember", "Save a persistent user memory after fresh approval.",
            """{"text":{"type":"string"}}""", "text"),
        Tool("git_status", "Show Git status.", """{}"""),
        Tool("git_diff", "Show a Git diff, optionally for one path.",
            """{"path":{"type":"string"},"args":{"type":"string"}}"""),
        Tool("git_log", "Show Git log entries.",
            """{"count":{"type":"string"},"args":{"type":"string"}}"""),
        Tool("git_add", "Stage Git paths after approval.",
            """{"args":{"type":"string"},"paths":{"type":"array","items":{"type":"string"}}}"""),
        Tool("git_commit", "Create a Git commit after approval.",
            """{"message":{"type":"string"}}""", "message"),
        Tool("git_branch", "List or create Git branches after approval.",
            """{"args":{"type":"string"}}"""),
        Tool("git_push", "Push Git refs after approval.", """{"args":{"type":"string"}}"""),
        Tool("git_pull", "Pull Git refs after approval.", """{"args":{"type":"string"}}"""),
        Tool("todo_add", "Add a session todo.", """{"text":{"type":"string"}}""", "text"),
        Tool("todo_check", "Mark a session todo complete.", """{"id":{"type":"integer"}}""", "id"),
        Tool("todo_uncheck", "Mark a session todo incomplete.", """{"id":{"type":"integer"}}""", "id"),
        Tool("todo_remove", "Remove a session todo.", """{"id":{"type":"integer"}}""", "id"),
        Tool("todo_list", "List session todos.", """{}"""),
        Tool("mcp_call", "Call a discovered MCP tool with JSON arguments.",
            """{"server":{"type":"string"},"tool":{"type":"string"},"arguments":{"type":"object"}}""", "server", "tool"),
    };

    static AgentToolDefinition Tool(
    string name,
    string description,
    string properties,
    params string[] required)
{
    string requiredJson = required.Length == 0
        ? ""
        : ",\"required\":[" + string.Join(",", required.Select(x => "\"" + x + "\"")) + "]";
    return new AgentToolDefinition(
        name,
        description,
        "{\"type\":\"object\",\"properties\":" + properties + requiredJson + ",\"additionalProperties\":false}");
    }
}
