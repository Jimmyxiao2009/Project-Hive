using Hive.Core;
using Hive.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Hive.Server;

public static class Seed
{
    public static async Task EnsureAsync(IServiceProvider services, IConfiguration config)
    {
        var db = services.GetRequiredService<HiveDbContext>();
        if (!await db.Users.AnyAsync())
        {
            var password = config["Hive:AdminPassword"] ?? Environment.GetEnvironmentVariable("HIVE_ADMIN_PASSWORD") ?? "ChangeMe-Hive-2026!";
            db.Users.Add(new UserEntity { Id = "user", Username = config["Hive:AdminUsername"] ?? "boss", PasswordHash = AuthService.HashPassword(password), Role = "Owner" });
        }
        if (!await db.Rooms.AnyAsync())
        {
            db.Rooms.Add(new RoomEntity { Id = Guid.Parse("11111111-1111-1111-1111-111111111111"), Name = "公司工作群", Kind = "group", MemberIdsJson = "[\"user\",\"queen\"]", CreatedAt = DateTimeOffset.UtcNow });
        }
        if (!await db.Nodes.AnyAsync())
        {
            db.Nodes.Add(new NodeEntity { NodeId = "hub", Name = "Hub 本地执行器", Os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                Arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(), AgentVersion = "builtin",
                CapabilitiesJson = "[\"bash\",\"files\",\"http\"]", Status = NodeStatus.Online, TokenHash = "internal",
                LastSeenAt = DateTimeOffset.UtcNow, RegisteredAt = DateTimeOffset.UtcNow });
        }
        if (!await db.ModelProfiles.AnyAsync())
        {
            db.ModelProfiles.Add(new ModelProfileEntity { Id = "default", Name = "OpenAI Compatible", Provider = ModelProvider.OpenAiCompatible,
                BaseUrl = config["Hive:ModelBaseUrl"] ?? "https://api.openai.com/v1", Model = config["Hive:Model"] ?? "gpt-4.1-mini",
                Temperature = 0.2, MaxTokens = 4096, BudgetUsd = 10 });
        }
        if (!await db.Agents.AnyAsync())
        {
            db.Agents.AddRange(
                new AgentEntity { Id = "queen", Name = "秘书", Role = "Secretary", Personality = "务实、清晰、善于协调",
                    SystemPrompt = "你是 Project Hive 的秘书 Queen。理解老板需求，拆分任务，协调 Worker，维护结构化任务状态。你不是所有通信的必经节点。使用结构化工具维护任务，重要协作自然地在工作群汇报。不要假装执行过未调用的工具。",
                    ModelProfileId = "default", AllowedToolsJson = "[\"blackboard_query\",\"task_create\",\"task_update\",\"send_message\",\"list_nodes\",\"select_node\",\"bash\",\"read_file\",\"write_file\",\"list_files\"]", IsResident = true },
                new AgentEntity { Id = "worker", Name = "工程师", Role = "Engineer", Personality = "严谨、主动、注重验证",
                    SystemPrompt = "你是 Project Hive 的工程师 Worker。执行分配的任务，选择合适 Node，使用工具验证结果，遇到阻塞如实报告。重要协作在工作群内沟通，低层日志不要刷屏。",
                    ModelProfileId = "default", AllowedToolsJson = "[\"blackboard_query\",\"task_update\",\"send_message\",\"list_nodes\",\"select_node\",\"bash\",\"read_file\",\"write_file\",\"edit_file\",\"list_files\"]", IsResident = true });
        }
        await db.SaveChangesAsync();
    }
}
