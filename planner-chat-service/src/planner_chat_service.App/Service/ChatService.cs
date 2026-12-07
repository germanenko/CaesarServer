using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using planner_chat_service.Core.Entities.Models;
using planner_chat_service.Core.Entities.Request;
using planner_chat_service.Core.IRepository;
using planner_chat_service.Core.IService;
using planner_client_package.Entities;
using planner_client_package.Entities.Request;
using planner_client_package.Entities.WebSockets;
using planner_common_package.Enums;
using planner_server_package;
using planner_server_package.Access;
using planner_server_package.Converters;
using planner_server_package.Events;
using planner_server_package.Events.Enums;
using planner_server_package.RabbitMQ;
using planner_server_package.Users;
using System;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;

namespace planner_chat_service.App.Service
{
    public class ChatService : IChatService
    {
        private readonly IChatRepository _chatRepository;
        private readonly INodeRepository _nodeRepository;
        private readonly IChatConnectionService _chatConnectionService;
        private readonly IChatConnector _chatConnector;
        private readonly IPublisherService _notifyService;
        private readonly IUserService _userService;
        private readonly IAccessService _accessService;
        private readonly ILogger<ChatService> _logger;

        public ChatService(
            IChatRepository chatRepository,
            INodeRepository nodeRepository,
            IChatConnectionService chatConnectionService,
            IChatConnector chatConnector,
            IPublisherService notifyService,
            IUserService userService,
            IAccessService accessService,
            ILogger<ChatService> logger)
        {
            _chatRepository = chatRepository;
            _nodeRepository = nodeRepository;
            _chatConnectionService = chatConnectionService;
            _chatConnector = chatConnector;
            _notifyService = notifyService;
            _userService = userService;
            _accessService = accessService;
            _logger = logger;
        }

        public async Task ConnectToChat(Guid accountId, Guid chatId, WebSocket socket, Guid sessionId)
        {
            var chat = await _chatRepository.GetAsync(chatId);
            if (chat == null)
            {
                _logger.LogInformation($"Chat {chatId} not exist");
                return;
            }

            var session = new ChatSession
            {
                AccountId = accountId,
                Ws = socket,
                SessionId = sessionId
            };

            var chatSettings = await _chatRepository.GetChatSettingsAsync(chatId, accountId);

            var hasAccess = await _accessService.CheckAccess(accountId, chatId, Permission.Read);

            if (chatSettings == null || !hasAccess)
            {
                _logger.LogInformation($"settings: {chatSettings}, access: {hasAccess}");

                return;
            }

            var accountChatSession = await _chatRepository.CreateOrGetAccountChatSessionAsync(sessionId, chatSettings.Id, chatSettings.DateLastViewing);
            if (accountChatSession == null)
            {
                _logger.LogInformation($"session: {accountChatSession}");
                return;
            }

            if (!_chatConnectionService.LobbyIsExist(chatId))
            {
                var chatMemberships = await _chatRepository.GetChatSettingsAsync(chatId);
                var userIds = chatMemberships.Select(e => e.AccountId).ToList();
                _chatConnectionService.AddLobby(chatId, userIds);
            }

            var lobby = _chatConnectionService.AddSessionToLobby(chatId, session);
            if (lobby == null)
                return;

            try
            {
                await _chatConnector.Invoke(accountId, chat, lobby, session, accountChatSession);
            }
            finally
            {
                _chatConnectionService.RemoveConnection(chatId, session);
            }
        }

        public async Task<ServiceResponse<ChatBody>> CreatePersonalChat(
            Guid accountId,
            Guid sessionId,
            CreateChatBody createChatBody)
        {
            var companion = await _userService.GetUserData(createChatBody.CompanionId);

            if (companion == null)
                return new ServiceResponse<ChatBody>
                {
                    StatusCode = HttpStatusCode.BadRequest,
                    IsSuccess = false,
                    PrimaryErrorCode = ErrorCode.NotFound,
                    ErrorCodes = [ErrorCode.NotFound],
                    Errors = ["User not found"]
                };


            var creator = await _userService.GetUserData(accountId);

            var participants = new List<ProfileBody>
            {
                creator,
                companion
            };

            var currentDate = DateTime.UtcNow;
            var result = await _chatRepository.AddPersonalChatAsync(accountId, participants, createChatBody, currentDate);
            if (result == null)
                return new ServiceResponse<ChatBody>
                {
                    StatusCode = HttpStatusCode.Conflict,
                    IsSuccess = false,
                    PrimaryErrorCode = ErrorCode.AlreadyExist,
                    ErrorCodes = [ErrorCode.AlreadyExist],
                    Errors = ["chat exist"]
                };

            var createChatEvent = new CreatePersonalChatEvent
            {
                Chat = BodyConverter.ClientToServerBody(result),
                ParticipantIds = [accountId, createChatBody.CompanionId]
            };

            _notifyService.Publish(createChatEvent, PublishEvent.CreatePersonalChat);
            _notifyService.Publish(createChatEvent, PublishEvent.AddAccountToChat);
            return new ServiceResponse<ChatBody>
            {
                StatusCode = HttpStatusCode.OK,
                IsSuccess = true,
                Body = result
            };
        }

        public async Task<ServiceResponse<IEnumerable<NodeBody>>> GetChats(
            List<Guid> chatsIds,
            Guid accountId
            //Guid sessionId,
            //ChatType chatType
            )
        {
            var chats = chatsIds;// await _chatRepository.GetAvailableChats(accountId, sessionId, chatType);

            foreach (var chat in chats)
            {
                chats.AddRange((await _chatRepository.GetMessagesAsync(chat, 30, 0)).Select(x => x.Id));
            }

            var nodes = await _nodeRepository.GetNodesByIds(chats);

            if (nodes.IsNullOrEmpty())
            {
                return new ServiceResponse<IEnumerable<NodeBody>>()
                {
                    IsSuccess = true,
                    StatusCode = System.Net.HttpStatusCode.OK
                };
            }

            var chatBodies = new List<ChatBody>();
            var messageBodies = new List<MessageBody>();
            var others = new List<NodeBody>();

            foreach (var node in nodes)
            {
                if (node is Chat chat)
                {
                    var chatState = await _chatRepository.GetOrCreateChatState(chat.Id);
                    var chatUserState = await _chatRepository.GetOrCreateChatUserState(chat.Id, accountId);
                    var chatEdit = await _chatRepository.GetLastChatEdit(chat.Id);

                    var chatBody = chat.ToNodeBody();

                    chatBody.Name = chat.ChatSettings.FirstOrDefault(x => x.AccountId == accountId)?.ChatName ?? "Chat";
                    chatBody.State = chatState.ToBody();
                    chatBody.UserState = chatUserState.ToBody();
                    chatBody.ChatEdit = chatEdit?.ToBody();
                    chatBody.ChatSettings = chat.ChatSettings.FirstOrDefault(x => x.AccountId == accountId)?.ToBody();

                    var partnerId = chat.ChatSettings.FirstOrDefault(x => x.AccountId != accountId)?.AccountId;

                    if (partnerId.HasValue)
                        chatBody.Partner = await _userService.GetUserData(partnerId.Value);

                    chatBodies.Add(chatBody);
                }
                else if (node is ChatMessage chatMessage)
                {
                    if (!chatMessage.IsDeleted)
                        messageBodies.Add(chatMessage.ToNodeBody());

                    var hiddenMessages = (await _chatRepository.GetUserHiddenMessagesForChat(accountId, chatMessage.ChatId.Value)).Select(x => x.ToNodeBody());

                    var hiddenIds = (await _chatRepository
                        .GetUserHiddenMessagesForChat(accountId, chatMessage.ChatId.Value))
                        .Select(x => x.Id)
                        .ToHashSet();

                    messageBodies.RemoveAll(x => hiddenIds.Contains(x.Id));
                }
                else
                {
                    others.Add(node.ToNodeBody());
                }
            }

            var result = others.Concat(chatBodies).Concat(messageBodies);

            return new ServiceResponse<IEnumerable<NodeBody>>()
            {
                IsSuccess = true,
                StatusCode = System.Net.HttpStatusCode.OK,
                Body = result
            };









            //var chats = await _chatRepository.GetChatBodies(accountId, sessionId, chatType);

            //var messages = new List<MessageBody>();

            //foreach (var chat in chats)
            //{
            //    if (chat.ChatType == ChatType.Personal)
            //    {
            //        var user = await _userService.GetUserData(chat.ParticipantIds.FirstOrDefault());
            //        chat.ImageUrl = user.UrlIcon;
            //        chat.Partner = user;
            //        chat.Name = user.Nickname;
            //    }

            //    var chatState = await _chatRepository.GetOrCreateChatState(chat.Id);
            //    var chatUserState = await _chatRepository.GetOrCreateChatUserState(chat.Id, accountId);
            //    var chatEdit = await _chatRepository.GetLastChatEdit(chat.Id);

            //    chat.Name = chat.ChatSettings.FirstOrDefault(x => x.AccountId == accountId)?.ChatName ?? "Chat";
            //    chat.State = chatState.ToBody();
            //    chat.UserState = chatUserState.ToBody();
            //    chat.ChatEdit = chatEdit?.ToBody();
            //    chat.ChatSettings = chat.ChatSettings.FirstOrDefault(x => x.AccountId == accountId)?.ToBody();

            //    var partnerId = chat.ChatSettings.FirstOrDefault(x => x.AccountId != accountId)?.AccountId;

            //    if (partnerId.HasValue)
            //        chatBody.Partner = await _userService.GetUserData(partnerId.Value);

            //    chatBodies.Add(chatBody);

            //    messages.AddRange((await _chatRepository.GetMessagesAsync(chat.Id, 30, 0, true)).Select(m => m.ToNodeBody()));
            //}

            //return new ServiceResponse<IEnumerable<NodeBody>>
            //{
            //    StatusCode = HttpStatusCode.OK,
            //    IsSuccess = true,
            //    Body = chats
            //};
            //var chats = await _chatRepository.GetChatBodies(accountId, sessionId, chatType);

            //var messages = new List<MessageBody>();

            //foreach (var chat in chats)
            //{
            //    if (chat.ChatType == ChatType.Personal)
            //    {
            //        var user = await _userService.GetUserData(chat.ParticipantIds.FirstOrDefault());
            //        chat.ImageUrl = user.UrlIcon;
            //        chat.Partner = user;
            //        chat.Name = user.Nickname;
            //    }

            //    var chatState = await _chatRepository.GetOrCreateChatState(chat.Id);
            //    var chatUserState = await _chatRepository.GetOrCreateChatUserState(chat.Id, accountId);
            //    var chatEdit = await _chatRepository.GetLastChatEdit(chat.Id);

            //    chat.Name = chat.ChatSettings.FirstOrDefault(x => x.AccountId == accountId)?.ChatName ?? "Chat";
            //    chat.State = chatState.ToBody();
            //    chat.UserState = chatUserState.ToBody();
            //    chat.ChatEdit = chatEdit?.ToBody();
            //    chat.ChatSettings = chat.ChatSettings.FirstOrDefault(x => x.AccountId == accountId)?.ToBody();

            //    var partnerId = chat.ChatSettings.FirstOrDefault(x => x.AccountId != accountId)?.AccountId;

            //    if (partnerId.HasValue)
            //        chatBody.Partner = await _userService.GetUserData(partnerId.Value);

            //    chatBodies.Add(chatBody);

            //    messages.AddRange((await _chatRepository.GetMessagesAsync(chat.Id, 30, 0, true)).Select(m => m.ToNodeBody()));
            //}

            //return new ServiceResponse<IEnumerable<NodeBody>>
            //{
            //    StatusCode = HttpStatusCode.OK,
            //    IsSuccess = true,
            //    Body = chats
            //};
        }



        public async Task<ServiceResponse<List<ChatStateBody>>> GetChatsManifest(Guid accountId, Guid sessionId, ChatType chatType)
        {
            var chats = await _chatRepository.GetAvailableChats(accountId, sessionId, chatType);

            var chatStates = await _chatRepository.GetChatStates(chats);

            return new ServiceResponse<List<ChatStateBody>>
            {
                StatusCode = HttpStatusCode.OK,
                IsSuccess = true,
                Body = chatStates.Select(cs => cs.ToBody()).ToList()
            };
        }


        public async Task<ServiceResponse<ChatBody>> GetChat(Guid accountId, Guid userSessionId, Guid chatId)
        {
            var chat = await _chatRepository.GetChat(accountId, userSessionId, chatId);

            //chat.Profile = await _userService.GetUserData(chat.ParticipantIds.FirstOrDefault());

            return new ServiceResponse<ChatBody>
            {
                StatusCode = HttpStatusCode.OK,
                IsSuccess = true,
                Body = chat
            };
        }

        public async Task<ServiceResponse<IEnumerable<MessageBody>>> GetMessages(Guid accountId, Guid chatId, DynamicDataLoadingOptions options)
        {
            var messages = await _chatRepository.GetMessagesAsync(chatId, options.Count, options.LoadPosition);
            return new ServiceResponse<IEnumerable<MessageBody>>
            {
                StatusCode = HttpStatusCode.OK,
                IsSuccess = true,
                Body = messages.Select(e => e.ToNodeBody())
            };
        }

        public async Task<ServiceResponse<MessageBody>> EditMessage(Guid accountId, EditMessageBody updatedMessage)
        {
            var existingMessage = await _chatRepository.GetMessageAsync(updatedMessage.MessageId);

            if (existingMessage == null)
            {
                return new ServiceResponse<MessageBody>
                {
                    StatusCode = HttpStatusCode.NotFound,
                    PrimaryErrorCode = ErrorCode.NotFound,
                    ErrorCodes = [ErrorCode.NotFound],
                    IsSuccess = false,
                    Errors = new[] { "Сообщения не существует" }
                };
            }

            var hasAccess = await _accessService.CheckAccess(accountId, existingMessage.Id, Permission.Write);

            if (hasAccess)
            {
                var message = await _chatRepository.UpdateMessage(accountId, updatedMessage);

                if (message == null)
                {
                    return new ServiceResponse<MessageBody>
                    {
                        StatusCode = HttpStatusCode.InternalServerError,
                        PrimaryErrorCode = ErrorCode.Infrastructure,
                        ErrorCodes = [ErrorCode.Infrastructure],
                        IsSuccess = false,
                        Errors = new[] { "Не удалось обновить сообщение" }
                    };
                }

                var messageEditedEvent = new MessageEditedEvent(message.Id, MessageState.Edited);

                await _notifyService.Publish(messageEditedEvent, PublishEvent.MessageEdited);

                ChatLobby? lobby = _chatConnectionService.GetConnections(message.ChatId.Value);

                var activeSessions = lobby.ActiveSessions.Values.Where(s => s.AccountId != accountId).ToList();

                await _chatConnector.SendMessage(activeSessions, message.ToNodeBody(), WebSocketMessageType.Text, lobby.AllChatUsers, message.ChatId.Value);

                return new ServiceResponse<MessageBody>
                {
                    StatusCode = HttpStatusCode.OK,
                    IsSuccess = true,
                    Body = message.ToNodeBody()
                };
            }

            return new ServiceResponse<MessageBody>
            {
                StatusCode = HttpStatusCode.Forbidden,
                IsSuccess = false,
                PrimaryErrorCode = ErrorCode.WriteDenied,
                ErrorCodes = [ErrorCode.WriteDenied],
                Errors = new[] { "Нет доступа" }
            };
        }

        public async Task<ServiceResponse<MessageBody>> DeleteMessage(Guid accountId, Guid messageId)
        {
            var existingMessage = await _chatRepository.GetMessageAsync(messageId);

            if (existingMessage == null)
            {
                return new ServiceResponse<MessageBody>
                {
                    StatusCode = HttpStatusCode.NotFound,
                    IsSuccess = false,
                    Errors = new[] { "Сообщения не существует" }
                };
            }

            var hasAccess = await _accessService.CheckAccess(accountId, existingMessage.Id, Permission.Write);

            if (hasAccess)
            {
                var message = await _chatRepository.DeleteMessage(accountId, messageId);

                if (message == null)
                {
                    return new ServiceResponse<MessageBody>
                    {
                        StatusCode = HttpStatusCode.InternalServerError,
                        IsSuccess = false,
                        Errors = new[] { "Не удалось удалить сообщение" }
                    };
                }

                var messageEditedEvent = new MessageEditedEvent(message.Id, MessageState.Deleted);

                await _notifyService.Publish(messageEditedEvent, PublishEvent.MessageEdited);

                ChatLobby? lobby = _chatConnectionService.GetConnections(message.ChatId.Value);

                var activeSessions = lobby.ActiveSessions.Values.Where(s => s.AccountId != accountId).ToList();

                await _chatConnector.SendMessageToConnectedUsers(activeSessions, new ChatMessageDeletedMessage() { MessageId = message.Id }, WebSocketMessageKind.ChatMessageDeleted, WebSocketMessageType.Text);

                return new ServiceResponse<MessageBody>
                {
                    StatusCode = HttpStatusCode.OK,
                    IsSuccess = true,
                    Body = message.ToNodeBody()
                };
            }

            return new ServiceResponse<MessageBody>
            {
                StatusCode = HttpStatusCode.Forbidden,
                IsSuccess = false,
                Errors = new[] { "Нет доступа" }
            };
        }

        public async Task<ServiceResponse<MessageBody>> DeleteMessageForMe(Guid accountId, Guid messageId)
        {
            var existingMessage = await _chatRepository.GetMessageAsync(messageId);

            if (existingMessage == null)
            {
                return new ServiceResponse<MessageBody>
                {
                    StatusCode = HttpStatusCode.NotFound,
                    IsSuccess = false,
                    Errors = new[] { "Сообщения не существует" }
                };
            }

            var hasAccess = await _accessService.CheckAccess(accountId, existingMessage.Id, Permission.Write);

            if (hasAccess)
            {
                var message = await _chatRepository.DeleteMessageForMe(accountId, messageId);

                if (message == null)
                {
                    return new ServiceResponse<MessageBody>
                    {
                        StatusCode = HttpStatusCode.InternalServerError,
                        IsSuccess = false,
                        Errors = new[] { "Не удалось удалить сообщение" }
                    };
                }

                var messageEditedEvent = new MessageEditedEvent(message.Id, MessageState.Deleted);

                await _notifyService.Publish(messageEditedEvent, PublishEvent.MessageEdited);

                return new ServiceResponse<MessageBody>
                {
                    StatusCode = HttpStatusCode.OK,
                    IsSuccess = true,
                    Body = message.ToNodeBody()
                };
            }

            return new ServiceResponse<MessageBody>
            {
                StatusCode = HttpStatusCode.Forbidden,
                IsSuccess = false,
                Errors = new[] { "Нет доступа" }
            };
        }

        public async Task<ServiceResponse<MessageBody>> SendMessage(
            Guid senderId, Guid? senderDeviceId, Guid receiverId, string content)
        {
            var chatSettings = await _chatRepository.GetPersonalChatSettingsAsync(senderId, receiverId);

            if (chatSettings == null)
            {
                return new ServiceResponse<MessageBody>
                {
                    StatusCode = HttpStatusCode.BadRequest,
                    IsSuccess = false,
                    Errors = new[] { "Chat not found" }
                };
            }

            var message = await _chatRepository.AddMessageAsync(MessageType.Mail, content, chatSettings.Chat, senderId, Guid.NewGuid(), null);

            ChatLobby lobby = _chatConnectionService.GetConnections(chatSettings.ChatId);

            if (!_chatConnectionService.LobbyIsExist(chatSettings.ChatId))
            {
                var chatMemberships = await _chatRepository.GetChatSettingsAsync(chatSettings.ChatId);
                var userIds = chatMemberships.Select(e => e.AccountId).ToList();
                lobby = _chatConnectionService.AddLobby(chatSettings.ChatId, userIds);
            }

            var messageBody = message.ToNodeBody();

            await _chatConnector.SendMessage(lobby.ActiveSessions.Values, messageBody, WebSocketMessageType.Text, lobby.AllChatUsers, chatSettings.ChatId);

            _chatConnectionService.RemoveLobby(chatSettings.ChatId);

            return new ServiceResponse<MessageBody>
            {
                StatusCode = HttpStatusCode.OK,
                IsSuccess = true,
                Body = message.ToNodeBody()
            };
        }

        public async Task<ServiceResponse<MessageBody>> SendMessageToChat(
            Guid senderId, Guid? senderDeviceId, Guid chatId, string content)
        {
            var chatSettings = (await _chatRepository.GetChatSettingsAsync(chatId)).FirstOrDefault();

            if (chatSettings == null)
            {
                return new ServiceResponse<MessageBody>
                {
                    StatusCode = HttpStatusCode.BadRequest,
                    IsSuccess = false,
                    Errors = new[] { "Chat not found" }
                };
            }

            var message = await _chatRepository.AddMessageAsync(MessageType.Mail, content, chatSettings.Chat, senderId, Guid.NewGuid(), senderDeviceId);

            ChatLobby? lobby = _chatConnectionService.GetConnections(chatSettings.ChatId);

            if (lobby == null)
            {
                return new ServiceResponse<MessageBody>
                {
                    StatusCode = HttpStatusCode.BadRequest,
                    IsSuccess = false,
                    Errors = new[] { "Lobby not found" }
                };
            }

            if (!_chatConnectionService.LobbyIsExist(chatSettings.ChatId))
            {
                var chatMemberships = await _chatRepository.GetChatSettingsAsync(chatSettings.ChatId);
                var userIds = chatMemberships.Select(e => e.AccountId).ToList();
                lobby = _chatConnectionService.AddLobby(chatSettings.ChatId, userIds);
            }

            await _chatConnector.SendMessage(lobby.ActiveSessions.Values, message.ToNodeBody(), WebSocketMessageType.Text, lobby.AllChatUsers, chatSettings.ChatId);

            _chatConnectionService.RemoveLobby(chatSettings.ChatId);

            return new ServiceResponse<MessageBody>
            {
                StatusCode = HttpStatusCode.OK,
                IsSuccess = true,
                Body = message.ToNodeBody()
            };
        }

        public async Task<ServiceResponse<bool>> CreateOrUpdateMessageDraft(Guid accountId, Guid chatId, string content)
        {
            var membership = await _chatRepository.GetChatSettingsAsync(chatId, accountId);

            if (membership == null)
            {
                return new ServiceResponse<bool>
                {
                    StatusCode = HttpStatusCode.Forbidden,
                    IsSuccess = false,
                    Errors = new[] { "Нет доступа" },
                    ErrorCodes = [ErrorCode.ReadDenied],
                    PrimaryErrorCode = ErrorCode.ReadDenied
                };
            }

            var result = await _chatRepository.CreateOrUpdateMessageDraft(membership, content);

            return new ServiceResponse<bool>
            {
                StatusCode = HttpStatusCode.OK,
                IsSuccess = true,
                Body = result
            };
        }

        public async Task<ServiceResponse<List<ChatSettingsBody>>> GetChatsSettings(Guid accountId)
        {
            var settings = await _chatRepository.GetChatSettingsByAccountIdAsync(accountId);

            return new ServiceResponse<List<ChatSettingsBody>>
            {
                StatusCode = HttpStatusCode.OK,
                IsSuccess = true,
                Body = settings.Select(x => x.ToBody()).ToList()
            };
        }
    }
}