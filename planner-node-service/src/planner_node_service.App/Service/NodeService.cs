using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using planner_client_package.Entities;
using planner_common_package.Entities;
using planner_common_package.Enums;
using planner_node_service.Core.IRepository;
using planner_node_service.Core.IService;
using planner_server_package;
using planner_server_package.Converters;
using planner_server_package.Events;
using planner_server_package.Events.Enums;
using planner_server_package.Interface;
using planner_server_package.RabbitMQ;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace planner_node_service.App.Service
{
    public class NodeService : INodeService
    {
        private readonly INodeRepository _nodeRepository;
        private readonly IScopeRepository _scopeRepository;
        private readonly IAccessRepository _accessRepository;
        private readonly ILogRepository _logRepository;
        private readonly IPublisherService _publisherService;
        private readonly ILogger<NodeService> _logger;

        public NodeService(
            INodeRepository nodeRepository, IAccessRepository accessRepository, IPublisherService notifyService, ILogRepository historyRepository, ILogger<NodeService> logger, IScopeRepository scopeRepository)
        {
            _nodeRepository = nodeRepository;
            _accessRepository = accessRepository;
            _publisherService = notifyService;
            _logRepository = historyRepository;
            _scopeRepository = scopeRepository;
            _logger = logger;
        }

        // Получение нод, принадлежащих данным rootIds (или всех нод, если rootIds не указаны), с учетом доступа и дополнительной информации из других сервисов
        public async Task<ServiceResponse<IEnumerable<NodeBody>>> GetNodes(Guid accountId, List<Guid>? rootIds = null)
        {
            // Получаем ноды из репозитория по данным rootIds (или все ноды, если rootIds не указаны)
            var nodes = await _nodeRepository.GetNodes(accountId, rootIds);

            if (nodes == null)
                return new ServiceResponse<IEnumerable<NodeBody>>()
                {
                    IsSuccess = false,
                    StatusCode = HttpStatusCode.OK
                };

            var bodies = nodes.Select(x => x.ToNodeBody()).ToList();

            // Список для хранения нод, по которым нужно сделать запросы в другие сервисы
            var requestBodies = new List<NodeBody>();

            // Список для хранения финальных результатов, которые будут возвращены клиенту
            var result = new List<NodeBody>();

            // Проверяем минимальный уровень доступа Read к каждой ноде и распределяем ноды между результатом и запросами к другим сервисам
            foreach (var body in bodies)
            {
                var hasAccess = await _accessRepository.CheckAccess(accountId, body.Id, Permission.Read);
                if (!hasAccess)
                {
                    result.Add(body);
                }
                else
                {
                    requestBodies.Add(body);
                }
            }

            // Получаем полные тела нод из других сервисов для тех нод и добавляем их в результат
            result.AddRange(await GetNodesFromDomainServices(accountId, requestBodies));

            // Заполняем ноды базовой информацией
            result = await FillNodes(accountId, result);

            result = result.DistinctBy(x => x.Id).ToList();

            return new ServiceResponse<IEnumerable<NodeBody>>()
            {
                IsSuccess = true,
                StatusCode = HttpStatusCode.OK,
                Body = result
            };
        }



        public async Task<ServiceResponse<IEnumerable<EntityVersionBody>>> GetNodesVersions(Guid accountId, List<Guid>? rootIds = null)
        {
            // Получаем ноды из репозитория по данным rootIds (или все ноды, если rootIds не указаны)
            var versions = await _nodeRepository.GetNodesVersionsTree(accountId, rootIds);

            if (versions.IsNullOrEmpty())
                return new ServiceResponse<IEnumerable<EntityVersionBody>>()
                {
                    IsSuccess = false,
                    StatusCode = HttpStatusCode.OK
                };

            // Список для хранения финальных результатов, которые будут возвращены клиенту
            var result = new List<EntityVersionBody>();

            // Проверяем минимальный уровень доступа Read к каждой ноде и распределяем ноды между результатом и запросами к другим сервисам
            foreach (var version in versions)
            {
                var hasAccess = await _accessRepository.CheckAccess(accountId, version.EntityId, Permission.Read);
                if (hasAccess)
                {
                    result.Add(version);
                }
            }

            result = result.DistinctBy(x => x.EntityId).ToList();

            return new ServiceResponse<IEnumerable<EntityVersionBody>>()
            {
                IsSuccess = true,
                StatusCode = HttpStatusCode.OK,
                Body = result
            };
        }



        // Получение нод по Id с учетом доступа и дополнительной информации из других сервисов
        public async Task<ServiceResponse<IEnumerable<NodeBody>>> GetNodesByIds(Guid accountId, List<Guid> nodeIds)
        {
            _logger.LogInformation($"GetNodesByIds called with accountId: {accountId} and nodeIds: {string.Join(", ", nodeIds)}");

            if (nodeIds.IsNullOrEmpty())
            {
                return new ServiceResponse<IEnumerable<NodeBody>>()
                {
                    IsSuccess = false,
                    StatusCode = HttpStatusCode.BadRequest
                };
            }

            var nodes = new List<NodeBody>();

            foreach (var nodeId in nodeIds)
            {
                // Проверяем доступ к ноде
                if (await _accessRepository.CheckAccess(accountId, nodeId, Permission.Meta))
                {
                    // Если доступ есть, получаем ноду
                    var node = await _nodeRepository.GetNode(nodeId);

                    if (node != null)
                    {
                        // Добавляем ноду в результат
                        nodes.Add(node.ToNodeBody());

                        //! исключил добавление скопа в ответ, тк запрос подразумевает получение конкретных нод по их Id, а не получение связанных скопов. Если нужно будет получать скопы, то лучше сделать отдельный метод для этого
                        // Получаем Scope ноды и добавляем его в результат, если он существует и отличается от самой ноды
                        //var scope = await _scopeRepository.GetNodeScope(nodeId);

                        //if (scope != null && scope.Id != node.Id)
                        //    nodes.Add(scope.ToNodeBody());
                    }
                }
            }

            // Список для хранения нод, по которым нужно сделать запросы в другие сервисы
            var requestBodies = new List<NodeBody>();

            // Список для хранения финальных результатов, которые будут возвращены клиенту
            var result = new List<NodeBody>();

            nodes = nodes.DistinctBy(x => x.Id).ToList();

            // Проверяем минимальный уровень доступа Read к каждой ноде и распределяем ноды между результатом и запросами к другим сервисам
            foreach (var node in nodes)
            {
                var hasAccess = await _accessRepository.CheckAccess(accountId, node.Id, Permission.Read);
                if (!hasAccess)
                {
                    result.Add(node);
                }
                else
                {
                    requestBodies.Add(node);
                }
            }

            // Получаем полные тела нод из других сервисов для тех нод и добавляем их в результат
            result.AddRange(await GetNodesFromDomainServices(accountId, requestBodies));

            // Заполняем ноды базовой информацией
            result = await FillNodes(accountId, result);

            result = result.DistinctBy(x => x.Id).ToList();

            return new ServiceResponse<IEnumerable<NodeBody>>()
            {
                IsSuccess = true,
                StatusCode = HttpStatusCode.OK,
                Body = result
            };
        }


        // Получение нод по Id с учетом доступа и дополнительной информации из других сервисов
        public async Task<ServiceResponse<IEnumerable<NodeBody>>> GetNodesByTypes(Guid accountId, List<NodeType> nodeTypes)
        {
            _logger.LogInformation($"GetNodesByIds called with accountId: {accountId} and nodeTypes: {string.Join(", ", nodeTypes)}");

            var nodes = await _nodeRepository.GetNodesByTypes(accountId, nodeTypes);

            var result = nodes.DistinctBy(x => x.Id).Select(x => x.ToNodeBody()).ToList();

            return new ServiceResponse<IEnumerable<NodeBody>>()
            {
                IsSuccess = true,
                StatusCode = HttpStatusCode.OK,
                Body = result
            };
        }


        // Добавление или обновление Scope
        public async Task<ServiceResponse<NodeBody>> AddOrUpdateScope(NodeBody nodeBody)
        {
            var newNode = await _nodeRepository.AddOrUpdateScope(nodeBody);

            return new ServiceResponse<NodeBody>()
            {
                IsSuccess = true,
                StatusCode = System.Net.HttpStatusCode.OK,
                Body = newNode
            };
        }


        // Добавление или обновление ноды
        public async Task<ServiceResponse<NodeBody>> AddOrUpdateNode(Guid accountId, NodeBody nodeBody)
        {
            if (nodeBody.Link != null)
            {
                var hasAccess = await _accessRepository.CheckAccess(accountId, nodeBody.Link.ParentId, Permission.Write);

                if (!hasAccess)
                {
                    return new ServiceResponse<NodeBody>()
                    {
                        IsSuccess = false,
                        StatusCode = System.Net.HttpStatusCode.Forbidden,
                        Errors = new[] { "Нет доступа" },
                        PrimaryErrorCode = ErrorCode.WriteDenied,
                        ErrorCodes = new List<ErrorCode> { ErrorCode.WriteDenied }
                    };
                }
            }

            var newNode = await _nodeRepository.AddOrUpdateNode(nodeBody);

            return new ServiceResponse<NodeBody>()
            {
                IsSuccess = true,
                StatusCode = System.Net.HttpStatusCode.OK,
                Body = newNode
            };
        }


        // Сервисное добавление или обновление ноды
        public async Task<ServiceResponse<NodeBody>> AddOrUpdateNode(NodeBody nodeBody)
        {
            var newNode = await _nodeRepository.AddOrUpdateNode(nodeBody);

            return new ServiceResponse<NodeBody>()
            {
                IsSuccess = true,
                StatusCode = System.Net.HttpStatusCode.OK,
                Body = newNode
            };
        }



        // Удаление ноды
        public async Task<ServiceResponse<bool>> DeleteNode(Guid accountId, Guid nodeId)
        {
            if (await _nodeRepository.GetNode(nodeId) == null)
            {
                return new ServiceResponse<bool>()
                {
                    IsSuccess = false,
                    StatusCode = System.Net.HttpStatusCode.BadRequest,
                    Errors = new[] { "Нет ноды" }
                };
            }

            if (await _accessRepository.CheckAccess(accountId, nodeId, Permission.Write) == false)
            {
                return new ServiceResponse<bool>()
                {
                    IsSuccess = false,
                    StatusCode = System.Net.HttpStatusCode.Forbidden,
                    Errors = new[] { "Нет доступа" }
                };
            }

            var newNode = await _nodeRepository.DeleteNode(accountId, nodeId);

            return new ServiceResponse<bool>()
            {
                IsSuccess = true,
                StatusCode = System.Net.HttpStatusCode.OK,
                Body = newNode
            };
        }


        // Изменение родителя ноды
        public async Task<ServiceResponse<NodeLinkBody>> ChangeNodeParent(Guid accountId, Guid nodeId, Guid newParentId, int position)
        {
            // Проверяем, что нода и новый родитель существуют
            var node = await _nodeRepository.GetNode(nodeId);
            var parent = await _nodeRepository.GetNode(newParentId);

            if (node == null || parent == null)
            {
                return new ServiceResponse<NodeLinkBody>()
                {
                    IsSuccess = false,
                    StatusCode = System.Net.HttpStatusCode.NotFound,
                    Errors = new[] { "Нет ноды или нового родителя" }
                };
            }

            // Проверяем, что у пользователя есть права на запись как к ноде, так и к новому родителю
            var nodeAccess = _accessRepository.CheckAccess(accountId, nodeId, Permission.Write);
            var newParentAccess = _accessRepository.CheckAccess(accountId, newParentId, Permission.Write);

            if (nodeAccess == null || newParentAccess == null)
            {
                return new ServiceResponse<NodeLinkBody>()
                {
                    IsSuccess = false,
                    StatusCode = System.Net.HttpStatusCode.Forbidden,
                    Errors = new[] { "Нет доступа" }
                };
            }

            // Получаем текущую связь ноды, чтобы понять, нужно ли ее создавать или изменять
            var link = await _nodeRepository.GetNodeLink(nodeId);
            var currentParent = link?.ParentNode;

            if (currentParent?.Id == newParentId)
            {
                return new ServiceResponse<NodeLinkBody>()
                {
                    IsSuccess = true,
                    StatusCode = System.Net.HttpStatusCode.OK,
                    Body = link?.ToBody()
                };
            }

            var nodeLink = new NodeLinkBody();

            // Если текущая связь есть, изменяем родителя, если нет - создаем новую связь
            if (currentParent != null)
            {
                nodeLink = await _nodeRepository.ChangeNodeParent(accountId, nodeId, newParentId, position);
            }
            else
            {
                nodeLink = (await _nodeRepository.AddOrUpdateNodeLink(new NodeLinkBody()
                {
                    ChildId = nodeId,
                    ParentId = newParentId,
                    Position = position,
                    RelationType = RelationType.Contains
                })).ToBody();
            }

            return new ServiceResponse<NodeLinkBody>()
            {
                IsSuccess = true,
                StatusCode = System.Net.HttpStatusCode.OK,
                Body = nodeLink
            };
        }

        // Изменение позиции ноды
        public async Task<ServiceResponse<NodeLinkBody>> ChangeNodePosition(Guid accountId, Guid nodeId, int newPosition)
        {
            // Проверяем, что нода существует
            var node = await _nodeRepository.GetNode(nodeId);

            if (node == null)
            {
                return new ServiceResponse<NodeLinkBody>()
                {
                    IsSuccess = false,
                    StatusCode = System.Net.HttpStatusCode.NotFound,
                    Errors = new[] { "Нет ноды" }
                };
            }

            // Проверяем, что у пользователя есть права на запись к ноде
            var nodeAccess = await _accessRepository.CheckAccess(accountId, nodeId, Permission.Write);

            if (nodeAccess == false)
            {
                return new ServiceResponse<NodeLinkBody>()
                {
                    IsSuccess = false,
                    StatusCode = System.Net.HttpStatusCode.Forbidden,
                    Errors = new[] { "Нет доступа" }
                };
            }

            // Получаем текущую связь ноды, чтобы понять, нужно ли ее создавать или изменять
            var link = await _nodeRepository.GetNodeLink(nodeId);

            var nodeLink = link?.ToBody();

            if (nodeLink?.Position == newPosition)
            {
                _logger.LogInformation($"Node link position is already {newPosition} for nodeId: {nodeId}");
                return new ServiceResponse<NodeLinkBody>()
                {
                    IsSuccess = true,
                    StatusCode = System.Net.HttpStatusCode.OK,
                    Body = nodeLink
                };
            }

            // Если текущая связь есть, изменяем позицию, если нет - возвращаем ошибку
            if (link != null)
            {
                nodeLink = await _nodeRepository.ChangeNodePosition(accountId, nodeId, newPosition);
            }
            else
            {
                return new ServiceResponse<NodeLinkBody>()
                {
                    IsSuccess = false,
                    StatusCode = System.Net.HttpStatusCode.BadRequest,
                    Errors = new[] { "Нет связи для изменения позиции" }
                };
            }

            return new ServiceResponse<NodeLinkBody>()
            {
                IsSuccess = true,
                StatusCode = System.Net.HttpStatusCode.OK,
                Body = nodeLink
            };
        }


        // Получение манифеста нод по списку ScopeIds
        public async Task<ServiceResponse<List<EntityVersionBody>>> GetManifests(Guid accountId, List<Guid> scopeIds)
        {
            // Получаем ноды, которые принадлежат данным ScopeIds
            var nodes = await GetNodesVersions(accountId, scopeIds);

            if (nodes.Body.IsNullOrEmpty())
            {
                return new ServiceResponse<List<EntityVersionBody>>()
                {
                    IsSuccess = true,
                    StatusCode = System.Net.HttpStatusCode.OK
                };
            }

            return new ServiceResponse<List<EntityVersionBody>>()
            {
                IsSuccess = true,
                StatusCode = System.Net.HttpStatusCode.OK,
                Body = nodes.Body.ToList()
            };
        }

        // Получение манифеста Scope
        public async Task<ServiceResponse<List<EntityVersionBody>>> GetScopeManifest(Guid accountId, Guid scopeId)
        {
            var scope = await _scopeRepository.GetNodeScopeAsync(scopeId);

            if (scope == null)
            {
                return new ServiceResponse<List<EntityVersionBody>>()
                {
                    IsSuccess = false,
                    StatusCode = System.Net.HttpStatusCode.NotFound,
                    PrimaryErrorCode = ErrorCode.NotFound,
                    ErrorCodes = [ErrorCode.NotFound],
                    Errors = ["Scope not found"]
                };
            }

            // Создаем список для хранения информации о версиях Scope'ов, который будет возвращен клиенту
            List<EntityVersionBody> logs = new List<EntityVersionBody>();

            var log = await _logRepository.GetLastLogForScope(scope.Id);

            if (log != null)
            {
                var entityVersion = new EntityVersionBody()
                {
                    EntityId = log.ScopeId,
                    Version = log.ScopeVersion
                };

                logs.Add(entityVersion);
            }

            return new ServiceResponse<List<EntityVersionBody>>()
            {
                IsSuccess = true,
                StatusCode = System.Net.HttpStatusCode.OK,
                Body = logs
            };
        }

        // Получение манифеста Scope'ов, к которым у пользователя есть доступ
        public async Task<ServiceResponse<List<EntityVersionBody>>> GetScopesManifest(Guid accountId)
        {
            // Получаем Scope'и, к которым у пользователя есть доступ

            var sw = Stopwatch.StartNew();

            var scopesIds = await _scopeRepository.GetScopesIds(accountId);

            _logger.LogInformation($"GetScopesManifest: Retrieved {scopesIds?.Count() ?? 0} scope IDs for account {accountId} in {sw.ElapsedMilliseconds} ms");


            if (scopesIds.IsNullOrEmpty())
            {
                return new ServiceResponse<List<EntityVersionBody>>()
                {
                    IsSuccess = true,
                    StatusCode = System.Net.HttpStatusCode.OK
                };
            }

            sw.Restart();

            // Создаем список для хранения информации о версиях Scope'ов, который будет возвращен клиенту
            var lastLogs = await _logRepository.GetLastLogsForScopes(scopesIds.ToList());

            _logger.LogInformation($"GetScopesManifest: Retrieved {scopesIds?.Count() ?? 0} scope IDs for account {accountId} in {sw.ElapsedMilliseconds} ms");
            sw.Stop();

            var logs = lastLogs.Select(log => new EntityVersionBody()
            {
                EntityId = log.ScopeId,
                Version = log.ScopeVersion
            }).ToList();

            return new ServiceResponse<List<EntityVersionBody>>()
            {
                IsSuccess = true,
                StatusCode = System.Net.HttpStatusCode.OK,
                Body = logs
            };
        }


        // Получение полных тел нод из других сервисов 
        public async Task<List<NodeBody>> GetNodesFromDomainServices(Guid accountId, List<NodeBody> requestBodies)
        {
            var result = new List<NodeBody>();

            var contentNodesTask = GetContentNodesByIdAsync(requestBodies);
            var chatNodesTask = GetChatNodesByIdAsync(accountId, requestBodies);

            var nodes = await Task.WhenAll(contentNodesTask, chatNodesTask);

            result.AddRange(contentNodesTask.Result ?? new List<NodeBody>());
            result.AddRange(chatNodesTask.Result ?? new List<NodeBody>());

            foreach (var node in result)
            {
                var matchingRequest = requestBodies.FirstOrDefault(r => r.Id == node.Id);
                if (matchingRequest != null)
                {
                    node.SyncKind = matchingRequest.SyncKind;
                    node.Version = matchingRequest.Version;
                    node.ScopeVersion = matchingRequest.ScopeVersion;
                }
            }

            return result;
        }

        // Загрузка нод, сохранение их в БД и отправка событий в другие сервисы для синхронизации данных
        public async Task<ServiceResponse<List<NodeBody>>> LoadNodes(List<NodeBody> nodeBodies, TokenPayload tokenPayload)
        {
            var newNodes = await _nodeRepository.AddOrUpdateNodes(nodeBodies);

            List<ISyncable> contentBodies = new List<ISyncable>();
            List<ISyncable> chatBodies = new List<ISyncable>();

            foreach (var item in nodeBodies)
            {
                _logger.LogInformation(JsonSerializer.Serialize(item));
                _logger.LogInformation(item.GetType().ToString());
            }

            contentBodies.AddRange(nodeBodies.OfType<BoardBody>().Select(x => BodyConverter.ClientToServerBody(x)).ToList());
            contentBodies.AddRange(nodeBodies.OfType<ColumnBody>().Select(x => BodyConverter.ClientToServerBody(x)).ToList());
            contentBodies.AddRange(nodeBodies.OfType<JobBody>().Select(x => BodyConverter.ClientToServerBody(x)).ToList());

            chatBodies.AddRange(nodeBodies.OfType<ChatBody>().Select(x => BodyConverter.ClientToServerBody(x)).ToList());
            chatBodies.AddRange(nodeBodies.OfType<MessageBody>().Select(x => BodyConverter.ClientToServerBody(x)).ToList());
            chatBodies.AddRange(nodeBodies.OfType<ChatSettingsBody>().Select(x => BodyConverter.ClientToServerBody(x)).ToList());


            _logger.LogInformation(contentBodies.Count.ToString());
            _logger.LogInformation(contentBodies[0].ToString());
            _logger.LogInformation(JsonSerializer.Serialize(contentBodies));


            SyncEntitiesEvent contentNodesEvent = new SyncEntitiesEvent()
            {
                TokenPayload = tokenPayload,
                Bodies = contentBodies
            };

            SyncEntitiesEvent chatNodesEvent = new SyncEntitiesEvent()
            {
                TokenPayload = tokenPayload,
                Bodies = chatBodies
            };

            _publisherService.Publish(contentNodesEvent, PublishEvent.ContentNodes);
            _publisherService.Publish(chatNodesEvent, PublishEvent.ChatNodes);

            return new ServiceResponse<List<NodeBody>>()
            {
                IsSuccess = true,
                StatusCode = System.Net.HttpStatusCode.OK,
                Body = nodeBodies
            };
        }

        // Получение полных тел нод из сервиса контента по списку Id нод
        public async Task<List<NodeBody>> GetContentNodesByIdAsync(List<NodeBody> nodes)
        {
            var client = new HttpClient()
            {
                BaseAddress = new Uri("http://planner-content-service:8080/api/"),
            };

            var nodeIds = nodes.Select(x => x.Id);

            var queryString = string.Join("&", nodeIds.Select(id => $"nodeIds={id}"));

            var response = await client.GetAsync($"content/getNodesByIds?{queryString}");

            if (response.StatusCode == HttpStatusCode.OK)
            {
                var resultString = await response.Content.ReadAsStringAsync();

                _logger.LogInformation(resultString);

                var options = new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = false,
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
                };

                var result = JsonSerializer.Deserialize<Response<List<NodeBody>>>(resultString, options);

                return result.Body;
            }
            else
            {
                _logger.LogInformation($"Error: {response.StatusCode}");
                return nodes;
            }
        }

        // Получение полных тел нод из сервиса чата по списку Id нод
        public async Task<List<NodeBody>> GetChatNodesByIdAsync(Guid accountId, List<NodeBody> nodes)
        {
            var client = new HttpClient()
            {
                BaseAddress = new Uri("http://planner-chat-service:8080/api/"),
            };

            var nodeIds = nodes.Select(x => x.Id);

            var queryString = string.Join("&", nodeIds.Select(id => $"nodeIds={id}&accountId={accountId}"));

            var response = await client.GetAsync($"chat/getNodesByIdsServer?{queryString}");

            if (response.StatusCode == HttpStatusCode.OK)
            {
                var resultString = await response.Content.ReadAsStringAsync();

                _logger.LogInformation(resultString);

                var options = new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = false,
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
                };

                var result = JsonSerializer.Deserialize<Response<List<NodeBody>>>(resultString, options);

                return result.Body;
            }
            else
            {
                _logger.LogInformation($"Error: {response.StatusCode}");
                return nodes;
            }
        }

        public async Task<List<NodeBody>> FillNodes(Guid accountId, List<NodeBody> nodes)
        {
            foreach (var body in nodes)
            {
                // Получаем ноду из репозитория, чтобы узнать ее версию, и добавляем эту информацию в тело ноды
                var node = await _nodeRepository.GetNode(body.Id);

                if (node != null)
                {
                    body.Version = node.Version;
                }
                else
                {
                    continue;
                }

                // Получаем историю изменений ноды, чтобы узнать, кто и когда в последний раз изменял ноду, и добавляем эту информацию в тело ноды
                var history = await _logRepository.GetLastHistory(body.Id);

                if (history != null)
                {
                    body.UpdatedBy = history.UpdatedById;
                    body.UpdatedAt = history.UpdatedAt;
                }

                // Если нода является Scope, получаем версию Scope из последнего лога для Scope и добавляем эту информацию в тело ноды
                if (body.SyncKind == SyncKind.Scope)
                {
                    var scopeLog = await _logRepository.GetLastLogForScope(body.Id);

                    if (scopeLog != null)
                        body.ScopeVersion = new ScopeVersionBody(scopeLog.ScopeId, scopeLog.ScopeVersion);
                }

                // Получаем информацию о родителе ноды и правила доступа к ноде, и добавляем эту информацию в тело ноды
                var link = await _nodeRepository.GetNodeLink(body.Id);
                var access = await _accessRepository.GetAccessRuleForNode(accountId, body.Id);

                if (link != null)
                    body.Link = link.ToBody();

                if (access != null)
                    body.AccessRule = access.ToBody();
            }

            return nodes;
        }
    }
}

