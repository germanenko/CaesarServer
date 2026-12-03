using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using planner_client_package.Entities;
using planner_client_package.Entities.Request;
using planner_client_package.Interface;
using planner_common_package.Enums;
using planner_content_service.Core.Entities.Models;
using planner_content_service.Core.IRepository;
using planner_content_service.Core.IService;
using planner_server_package;
using planner_server_package.Access;
using planner_server_package.Converters;
using planner_server_package.Events;
using planner_server_package.Events.Enums;
using planner_server_package.Idempotency.Enum;
using planner_server_package.Node;
using planner_server_package.RabbitMQ;
using System.Net;
using System.Text.Json;

namespace planner_content_service.App.Service
{
    public class BoardService : IBoardService
    {
        private readonly IBoardRepository _boardRepository;
        private readonly IAccessService _accessService;
        private readonly planner_server_package.Node.INodeService _nodeService;
        private readonly ILogger<BoardService> _logger;

        public BoardService(IBoardRepository boardRepository, IPublisherService publisherService, ILogger<BoardService> logger, IAccessService accessService, planner_server_package.Node.INodeService nodeService)
        {
            _boardRepository = boardRepository;
            _logger = logger;
            _accessService = accessService;
            _nodeService = nodeService;
        }

        public async Task<ServiceResponse<ColumnBody>> CreateOrUpdateColumn(Guid requestId, Guid accountId, ColumnBodyRequest column, CancellationToken cancellationToken = default)
        {
            var columnBody = new ColumnBody() { Id = column.Id, Name = column.Name, Props = column.Props, Type = NodeType.Column, UpdatedBy = accountId, SyncKind = SyncKind.None, Link = column.Link };

            var response = await _nodeService.CreateOrUpdateNode(accountId, requestId, columnBody, OperationName.CreateOrUpdateColumn);

            if (!response.IsSuccess)
            {
                return new ServiceResponse<ColumnBody>
                {
                    IsSuccess = false,
                    StatusCode = response.StatusCode,
                    ErrorCodes = response.ErrorCodes,
                    Errors = response.Errors
                };
            }

            var result = await _boardRepository.CreateOrUpdateColumn(columnBody, accountId, cancellationToken);

            if (result == null)
            {
                return new ServiceResponse<ColumnBody>
                {
                    IsSuccess = false,
                    StatusCode = HttpStatusCode.BadRequest,
                    ErrorCodes = [ErrorCode.Infrastructure]
                };
            }

            return new ServiceResponse<ColumnBody>
            {
                IsSuccess = true,
                StatusCode = HttpStatusCode.OK,
                Body = result.ApplyNodeMetadata(response.Body)
            };
        }

        public async Task<ServiceResponse<List<ColumnBody>>> CreateBaseColumns(Guid accountId, Guid boardId, CancellationToken cancellationToken = default)
        {
            var columnId = Guid.NewGuid();

            ColumnBody reminderColumn = new ColumnBody()
            {
                Id = columnId,
                Name = "Reminders",
                Type = NodeType.Column,
                PublicationStatus = PublicationStatus.Active,
                UpdatedAt = DateTime.UtcNow,
                UpdatedBy = accountId,
                Link = new NodeLinkBody()
                {
                    Id = Guid.NewGuid(),
                    ChildId = columnId,
                    ParentId = boardId,
                    RelationType = RelationType.Contains
                }
            };

            List<ColumnBody> columns = new List<ColumnBody>();

            columns.Add(reminderColumn);

            foreach (var column in columns)
            {
                //CreateNodeEvent columnEvent = new CreateNodeEvent()
                //{
                //    Node = BodyConverter.ClientToServerBody(reminderColumn),
                //    CreatorId = accountId
                //};

                var response = await _nodeService.CreateOrUpdateNode(accountId, Guid.NewGuid(), column, OperationName.CreateOrUpdateColumn);

                //var request = await _publisherService.Publish(columnEvent, PublishEvent.CreateNode);

                if (!response.IsSuccess)
                {
                    return new ServiceResponse<List<ColumnBody>>
                    {
                        IsSuccess = response.IsSuccess,
                        StatusCode = response.StatusCode,
                        ErrorCodes = response.ErrorCodes,
                        Errors = response.Errors
                    };
                }
            }


            var result = await _boardRepository.CreateOrUpdateColumns(columns, accountId, cancellationToken);

            if (result == null)
            {
                return new ServiceResponse<List<ColumnBody>>
                {
                    IsSuccess = false,
                    StatusCode = HttpStatusCode.BadRequest,
                    ErrorCodes = [ErrorCode.Infrastructure]
                };
            }

            return new ServiceResponse<List<ColumnBody>>
            {
                IsSuccess = true,
                StatusCode = HttpStatusCode.OK,
                Body = result
            };
        }

        public async Task<ServiceResponse<List<ColumnBody>>> CreateOrUpdateColumns(Guid accountId, List<ColumnBody> columns, CancellationToken cancellationToken = default)
        {
            List<ColumnBody>? newColumns = new List<ColumnBody>();
            List<ColumnBody> columnsToStore = new List<ColumnBody>();
            foreach (var column in columns)
            {
                var hasAccess = await _accessService.CheckAccess(accountId, column.Id, Permission.Write);

                if (hasAccess)
                {
                    columnsToStore.Add(column);
                }
            }

            newColumns = await _boardRepository.CreateOrUpdateColumns(columnsToStore, accountId, cancellationToken);

            if (newColumns == null)
            {
                return new ServiceResponse<List<ColumnBody>>
                {
                    IsSuccess = false,
                    StatusCode = HttpStatusCode.BadRequest,
                    ErrorCodes = [ErrorCode.Infrastructure]
                };
            }

            return new ServiceResponse<List<ColumnBody>>
            {
                IsSuccess = true,
                StatusCode = HttpStatusCode.OK,
                Body = newColumns
            };
        }

        public async Task<ServiceResponse<List<BoardBody>>> CreateOrUpdateBoards(List<CreateOrUpdateBoardBody> bodies, Guid accountId, CancellationToken cancellationToken = default)
        {
            var boardBodies = bodies.Select(body => new BoardBody() { Id = body.Id, Name = body.Name, Props = body.Props, Type = NodeType.Board, UpdatedBy = accountId }).ToList();

            List<Guid> newBoardsIds = new List<Guid>();

            foreach (var body in bodies)
            {
                var hasBoard = (await _boardRepository.GetBoardById(body.Id, cancellationToken)) != null;

                if (!hasBoard)
                    newBoardsIds.Add(body.Id);
            }

            var result = await _boardRepository.CreateOrUpdateBoards(boardBodies, accountId, cancellationToken);

            if (result is null)
            {
                return new ServiceResponse<List<BoardBody>>
                {
                    IsSuccess = false,
                    StatusCode = HttpStatusCode.InternalServerError,
                    ErrorCodes = [ErrorCode.Infrastructure]
                };
            }

            foreach (var boardId in newBoardsIds)
            {
                await CreateBaseColumns(accountId, boardId);
            }

            return new ServiceResponse<List<BoardBody>>
            {
                IsSuccess = true,
                StatusCode = HttpStatusCode.OK,
                Body = result
            };
        }

        public async Task<ServiceResponse<BoardBody>> CreateOrUpdateBoardAsync(Guid requestId, CreateOrUpdateBoardBody body, Guid accountId, CancellationToken cancellationToken = default)
        {
            var boardBody = new BoardBody() { Id = body.Id, Name = body.Name, Props = body.Props, Type = NodeType.Board, UpdatedBy = accountId, SyncKind = SyncKind.Scope };

            //var boardEvent = new CreateNodeEvent()
            //{
            //    Node = BodyConverter.ClientToServerBody(boardBody),
            //    CreatorId = accountId
            //};

            //var response = await _publisherService.Publish(boardEvent, PublishEvent.CreateNode);
            var response = await _nodeService.CreateOrUpdateNode(accountId, requestId, boardBody, OperationName.CreateOrUpdateBoard);

            _logger.LogInformation(JsonSerializer.Serialize(response));

            if (!response.IsSuccess)
            {
                _logger.LogInformation($"Board not created {response.StatusCode}");
                return new ServiceResponse<BoardBody>
                {
                    IsSuccess = response.IsSuccess,
                    StatusCode = response.StatusCode,
                    Errors = response.Errors,
                    ErrorCodes = response.ErrorCodes
                };
            }

            //NodeBody responseBody = new NodeBody();
            //if (response.Body != null)
            //{
            //    if (response.Body is JsonElement jsonElement)
            //    {
            //        responseBody = JsonSerializer.Deserialize<NodeBody>(jsonElement);
            //    }
            //}

            var hasBoard = await _boardRepository.GetBoardById(body.Id, cancellationToken);

            var result = await _boardRepository.CreateOrUpdateBoardAsync(boardBody, accountId, cancellationToken);

            if (result is null)
            {
                return new ServiceResponse<BoardBody>
                {
                    IsSuccess = false,
                    StatusCode = HttpStatusCode.InternalServerError,
                    ErrorCodes = [ErrorCode.Infrastructure]
                };
            }

            if (hasBoard == null)
            {
                var columns = await CreateBaseColumns(accountId, body.Id);

                result.Childs = columns.Body;
            }

            return new ServiceResponse<BoardBody>
            {
                IsSuccess = true,
                StatusCode = HttpStatusCode.OK,
                Body = result.ApplyNodeMetadata(response.Body)
            };
        }

        public async Task<ServiceResponse<TaskColumnBody>> AddDefaultColumn(Guid accountId, TaskColumnRequest taskColumn, CancellationToken cancellationToken = default)
        {
            var existingColumn = await _boardRepository.GetColumnById(taskColumn.ColumnId, cancellationToken);

            if (existingColumn == null)
                return new ServiceResponse<TaskColumnBody>
                {
                    IsSuccess = false,
                    StatusCode = HttpStatusCode.BadRequest
                };

            var existingTaskColumn = await _boardRepository.GetUserTaskColumn(accountId, taskColumn.ColumnId, taskColumn.ChatId, cancellationToken);

            if (existingTaskColumn != null)
                return new ServiceResponse<TaskColumnBody>
                {
                    IsSuccess = false,
                    StatusCode = HttpStatusCode.Conflict
                };

            var taskColumnBody = await _boardRepository.AddTaskColumn(accountId, taskColumn, cancellationToken);

            return new ServiceResponse<TaskColumnBody>
            {
                IsSuccess = true,
                StatusCode = HttpStatusCode.OK,
                Body = taskColumnBody
            };
        }


        public async Task<ServiceResponse<Guid>> RemoveDefaultColumnAsync(Guid accountId, TaskColumnRequest taskColumn, CancellationToken cancellationToken = default)
        {
            var existingColumn = await _boardRepository.GetColumnById(taskColumn.ColumnId, cancellationToken);

            if (existingColumn == null)
                return new ServiceResponse<Guid>
                {
                    IsSuccess = false,
                    StatusCode = HttpStatusCode.NotFound,
                    ErrorCodes = [ErrorCode.ValidationError],
                    PrimaryErrorCode = ErrorCode.ValidationError
                };

            var existingTaskColumn = await _boardRepository.GetUserTaskColumn(accountId, taskColumn.ColumnId, taskColumn.ChatId, cancellationToken);

            if (existingTaskColumn == null)
            {
                return new ServiceResponse<Guid>
                {
                    IsSuccess = false,
                    StatusCode = HttpStatusCode.NotFound,
                    ErrorCodes = [ErrorCode.ValidationError],
                    PrimaryErrorCode = ErrorCode.ValidationError
                };
            }

            var result = await _boardRepository.RemoveTaskColumn(existingTaskColumn.Id, cancellationToken);

            if (!result.HasValue)
            {
                return new ServiceResponse<Guid>
                {
                    IsSuccess = false,
                    StatusCode = HttpStatusCode.InternalServerError,
                    ErrorCodes = [ErrorCode.Infrastructure]
                };
            }

            return new ServiceResponse<Guid>
            {
                IsSuccess = true,
                StatusCode = HttpStatusCode.OK,
                Body = result.Value
            };
        }



        public async Task<ServiceResponse<List<TaskColumnBody>>> AddDefaultColumns(Guid accountId, TaskColumnsRequest taskColumns, CancellationToken cancellationToken = default)
        {
            var results = new List<TaskColumnBody>();

            foreach (var x in taskColumns.ColumnIds)
            {
                var result = await AddDefaultColumn(
                    accountId,
                    new TaskColumnRequest { ColumnId = x, ChatId = taskColumns.ChatId },
                    cancellationToken);
                results.Add(result.Body);
            }

            return new ServiceResponse<List<TaskColumnBody>>
            {
                IsSuccess = true,
                StatusCode = HttpStatusCode.OK,
                Body = results
            };
        }


        public async Task<ServiceResponse<List<TaskColumnBody>>> GetDefaultColumns(Guid accountId, CancellationToken cancellationToken = default)
        {
            var columns = await _boardRepository.GetAllUserTaskColumns(accountId, cancellationToken);

            if (columns.IsNullOrEmpty())
            {
                return new ServiceResponse<List<TaskColumnBody>>
                {
                    IsSuccess = false,
                    StatusCode = HttpStatusCode.NotFound
                };
            }

            return new ServiceResponse<List<TaskColumnBody>>
            {
                IsSuccess = true,
                StatusCode = HttpStatusCode.OK,
                Body = columns
            };
        }
    }
}