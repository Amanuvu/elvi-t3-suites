namespace Elvi.QQSuite.OneBot;

public static class OneBotExtensions
{
    public static Task<SendResult?> SendPrivateMessage(this OneBotClient client, long userId, string message) =>
        client.CallActionAsync<SendResult>("send_private_msg", new { user_id = userId, message });

    public static Task<SendResult?> SendGroupMessage(this OneBotClient client, long groupId, string message) =>
        client.CallActionAsync<SendResult>("send_group_msg", new { group_id = groupId, message });

    public static Task UploadPrivateFile(this OneBotClient client, long userId, string filePath, string name) =>
        client.CallActionAsync<object>("upload_private_file", new UploadFileParams { UserId = userId, File = filePath, Name = name });

    public static Task UploadGroupFile(this OneBotClient client, long groupId, string filePath, string name) =>
        client.CallActionAsync<object>("upload_group_file", new UploadFileParams { GroupId = groupId, File = filePath, Name = name });

    public static Task<OneBotFile?> GetPrivateFileUrl(this OneBotClient client, string fileId) =>
        client.CallActionAsync<OneBotFile>("get_private_file_url", new { file_id = fileId });

    public static Task<OneBotFile?> GetGroupFileUrl(this OneBotClient client, long groupId, string fileId) =>
        client.CallActionAsync<OneBotFile>("get_group_file_url", new { group_id = groupId, file_id = fileId });

    public static Task<OneBotMessageEvent?> GetMessage(this OneBotClient client, long messageId) =>
        client.CallActionAsync<OneBotMessageEvent>("get_msg", new { message_id = messageId });

    public static async Task<List<OneBotForwardMessage>?> GetForwardMessage(this OneBotClient client, string forwardId)
    {
        OneBotForwardData? data = await client.CallActionAsync<OneBotForwardData>("get_forward_msg", new { id = forwardId });
        return data?.Messages;
    }

    public static async Task<List<OneBotMessageEvent>?> GetGroupMsgHistory(this OneBotClient client, long groupId, long? messageSeq = null, int count = 20)
    {
        OneBotGroupHistoryData? data = await client.CallActionAsync<OneBotGroupHistoryData>(
            "get_group_msg_history",
            new { group_id = groupId, message_seq = messageSeq, count });
        return data?.Messages;
    }
}
