using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using planner_client_package.Entities;
using planner_common_package.Enums;
using planner_node_service.Core.Entities.Models;
using planner_node_service.Core.IRepository;
using planner_node_service.Infrastructure.Data;
using planner_server_package.Events;
using planner_server_package.Events.Enums;
using planner_server_package.RabbitMQ;
using System.Text.Json;
using static NpgsqlTypes.NpgsqlTsQuery;

namespace planner_node_service.Infrastructure.Repository
{
    public class NodeRepository : INodeRepository
    {
        private readonly NodeDbContext _context;
        private readonly ILogger<NodeRepository> _logger;
        private readonly IScopeRepository _scopeRepository;
        private readonly ILogRepository _logRepository;
        private readonly IPublisherService _publisherService;

        public NodeRepository(NodeDbContext context, ILogger<NodeRepository> logger, IScopeRepository scopeRepository, ILogRepository logRepository, IPublisherService publisherService)
        {
            _context = context;
            _logger = logger;
            _scopeRepository = scopeRepository;
            _logRepository = logRepository;
            _publisherService = publisherService;
        }

        public async Task<List<NodeBody>> AddOrUpdateNodes(List<NodeBody> nodes)
        {
            List<NodeBody> newNodes = new List<NodeBody>();
            foreach (var node in nodes)
            {
                newNodes.Add(await AddOrUpdateNode(node));
            }
            return newNodes;
        }

        public async Task<NodeBody> AddOrUpdateScope(NodeBody nodeBody)
        {
            var existingScope = await _context.Nodes
                .FirstOrDefaultAsync(x => x.Id == nodeBody.Id);

            if (existingScope != null)
            {
                var existingScopeBody = existingScope.ToNodeBody();

                if (!existingScopeBody.Equals(nodeBody))
                {
                    existingScope.Name = nodeBody.Name;
                    existingScope.Props = nodeBody.Props;
                    existingScope.Version++;

                    await AddContentLog(nodeBody.Id, nodeBody.Id);

                    await _context.History.AddAsync(new History() { Id = Guid.NewGuid(), UpdatedById = nodeBody.UpdatedBy, Action = ActionType.Update, NodeId = nodeBody.Id, UpdatedAt = nodeBody.UpdatedAt });

                    await _context.SaveChangesAsync();

                    var directUserIds = _context.AccessRules
                        .Where(ar => ar.Subject is UserAccessSubject && ar.NodeId == nodeBody.Id)
                        .Select(ar => ((UserAccessSubject)ar.Subject).AccountId)
                        .ToList();

                    var userIdsFromGroups = _context.AccessRules
                        .Where(ar => ar.Subject is GroupAccessSubject && ar.NodeId == nodeBody.Id)
                        .Select(ar => (GroupAccessSubject)ar.Subject)
                        .SelectMany(group => group.Members.Select(m => m.AccountId))
                        .Distinct()
                        .ToList();

                    var allUserIds = directUserIds
                        .Concat(userIdsFromGroups)
                        .Distinct()
                        .ToList();

                    allUserIds.Remove(nodeBody.UpdatedBy);

                    var scopeUpdated = new ScopeUpdatedEvent() { ScopeId = nodeBody.Id, AccountIds = allUserIds };

                    await _publisherService.Publish(scopeUpdated, PublishEvent.ScopeUpdated);
                }

                var resultScopeBody = existingScope.ToNodeBody();

                var lastScopeLog = await _logRepository.GetLastLogForScope(resultScopeBody.Id);

                if (lastScopeLog != null)
                    resultScopeBody.ScopeVersion = new ScopeVersionBody(lastScopeLog.ScopeId, lastScopeLog.ScopeVersion);

                return resultScopeBody;
            }

            await AddContentLog(nodeBody.Id, nodeBody.Id);

            var node = new Node()
            {
                Id = nodeBody.Id,
                Name = nodeBody.Name,
                Type = nodeBody.Type,
                //Cursor = cursor,
                SyncKind = SyncKind.Scope,
                //BodyJson = JsonSerializer.Serialize(nodeBody)
            };

            var result = (await _context.Nodes.AddAsync(node)).Entity;

            var nodeLink = new NodeLink
            {
                Id = Guid.NewGuid(),
                ParentId = node.Id,
                ChildId = node.Id,
                RelationType = RelationType.Me
            };

            // Если это новый скоуп, то создаем связь самого себя с самим собой и правило доступа для создателя
            await _context.History.AddAsync(new History() { Id = Guid.NewGuid(), UpdatedById = nodeBody.UpdatedBy, Action = ActionType.Create, NodeId = nodeBody.Id, UpdatedAt = nodeBody.UpdatedAt });

            var rule = await AddAccessRule(nodeBody.UpdatedBy, node);

            await _context.SaveChangesAsync();

            var body = result.ToNodeBody();

            // Устанавливаем правило доступа в ответ
            body.AccessRule = rule.ToBody();

            // Получаем последний лог для этого скопа и устанавливае в теле ответа
            var lastNewScopeLog = await _logRepository.GetLastLogForScope(body.Id);

            if (lastNewScopeLog != null)
                body.ScopeVersion = new ScopeVersionBody(lastNewScopeLog.ScopeId, lastNewScopeLog.ScopeVersion);

            return body;
        }

        public async Task<AccessRule> AddAccessRule(Guid accountId, Node node)
        {
            var subject = await _context.UserAccessSubjects.FirstOrDefaultAsync(x => x.AccountId == accountId);
            if (subject == null)
            {
                subject = (await _context.UserAccessSubjects.AddAsync(new UserAccessSubject() { AccountId = accountId })).Entity;
            }

            var rule = (await _context.AccessRules.AddAsync(new AccessRule() { NodeId = node.Id, SubjectId = subject.Id, Permission = Permission.Write })).Entity;

            return rule;
        }

        public async Task<NodeBody> AddOrUpdateNode(NodeBody nodeBody)
        {
            var existingNode = await _context.Nodes
                .Where(x => x.Id == nodeBody.Id)
                .FirstOrDefaultAsync();

            var action = existingNode != null ? ActionType.Update : ActionType.Create;

            if (nodeBody.Link != null)
            {
                var scope = await _scopeRepository.GetNodeScopeAsync(nodeBody.Link.ParentId);

                if (scope != null)
                {
                    await AddContentLog(scope.Id, nodeBody.Id);
                }
            }

            var node = new Node()
            {
                Id = nodeBody.Id,
                Name = nodeBody.Name,
                Type = nodeBody.Type,
                Props = nodeBody.Props,
                SyncKind = nodeBody.SyncKind
                //BodyJson = JsonSerializer.Serialize(nodeBody)
                //Cursor = cursor
            };

            if (existingNode == null)
            {
                var result = (await _context.Nodes.AddAsync(node)).Entity;

                NodeLink? nodeLink = null;

                if (nodeBody.Link != null)
                {
                    var lastLink = await _context.NodeLinks.Where(x => x.ParentId == nodeBody.Link.ParentId).OrderBy(x => x.Position).LastOrDefaultAsync();

                    var position = lastLink != null ? lastLink.Position + 1 : 0;

                    nodeLink = new NodeLink()
                    {
                        Id = nodeBody.Link.Id,
                        ChildId = result.Id,
                        ParentId = nodeBody.Link.ParentId,
                        RelationType = nodeBody.Link.RelationType,
                        Position = position
                    };

                    //await _context.NodeLinks.AddAsync(nodeLink);
                    await AddOrUpdateNodeLink(nodeBody.Link);

                    //await RecalculateNodeLinkPositions(nodeBody.Link.ParentId);
                }

                await _context.History.AddAsync(new History() { Id = Guid.NewGuid(), UpdatedById = nodeBody.UpdatedBy, Action = action, NodeId = nodeBody.Id, UpdatedAt = nodeBody.UpdatedAt });

                AccessRuleBody rule = null;

                if (nodeBody.Link == null) rule = (await AddAccessRule(nodeBody.UpdatedBy, node)).ToBody();

                if (nodeBody.SyncKind == SyncKind.Scope)
                    await AddInitialContentLog(nodeBody.Id);

                await _context.SaveChangesAsync();

                var log = await _scopeRepository.GetScopeVersionByChildNode(nodeBody.Id);

                var body = result.ToNodeBody();
                body.AccessRule = rule;
                body.Link = nodeLink?.ToBody();

                if (log != null)
                    body.ScopeVersion = new ScopeVersionBody(log.ScopeId, log.ScopeVersion);

                return body;
            }
            else
            {
                if (existingNode.Equals(node)) return existingNode.ToNodeBody();

                existingNode.Name = node.Name;
                existingNode.Props = node.Props;

                //_context.Entry(existingNode).CurrentValues.SetValues(node);

                existingNode.Version++;

                await _context.SaveChangesAsync();

                return existingNode.ToNodeBody();
            }
        }

        public async Task<bool> DeleteNode(Guid accountId, Guid nodeId)
        {
            var node = await _context.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId);

            if (node == null) return false;

            var scope = await _scopeRepository.GetNodeScopeAsync(node.Id);

            if (scope != null)
            {
                await AddContentLog(scope.Id, nodeId, ActionType.Delete);
            }

            _context.Remove(node);

            await _context.SaveChangesAsync();

            return true;
        }

        public async Task<NodeLink> AddOrUpdateNodeLink(NodeLinkBody newNodeLink)
        {
            var existingNode = await _context.NodeLinks
                .Where(x => x.ChildId == newNodeLink.ChildId && x.ParentId == newNodeLink.ParentId)
                .FirstOrDefaultAsync();

            if (existingNode == null)
            {
                existingNode = new NodeLink
                {
                    Id = newNodeLink.Id,
                    ParentId = newNodeLink.ParentId,
                    ChildId = newNodeLink.ChildId,
                    RelationType = newNodeLink.RelationType,
                    Position = newNodeLink.Position
                };

                existingNode = (await _context.NodeLinks.AddAsync(existingNode)).Entity;

                await _context.SaveChangesAsync();

                await RecalculateNodeLinkPositionsAfter(existingNode.ParentId, newNodeLink.Position, newNodeLink.Id);

                return existingNode;
            }
            else
            {
                existingNode.RelationType = newNodeLink.RelationType;
            }

            await RecalculatePositions(existingNode, newNodeLink.Position);
            //var swapLink = await _context.NodeLinks.FirstOrDefaultAsync(x => x.Id != existingNode.Id && x.ParentId == existingNode.ParentId && x.Position == newNodeLink.Position);

            //var oldPosition = existingNode.Position;
            //existingNode.Position = newNodeLink.Position;
            //if (swapLink != null)
            //{
            //    swapLink.Position += newNodeLink.Position > existingNode.Position ? -1 : 1;

            //    if (Math.Abs(newNodeLink.Position - oldPosition) > 1)
            //    {
            //        if (newNodeLink.Position > oldPosition)
            //        {
            //            await RecalculateNodeLinkPositionsBefore(existingNode.ParentId, newNodeLink.Position, swapLink.Id);
            //        }
            //        else
            //        {
            //            await RecalculateNodeLinkPositionsAfter(existingNode.ParentId, newNodeLink.Position, swapLink.Id);
            //        }
            //    }
            //}

            await _context.SaveChangesAsync();
            return existingNode;
        }


        public async Task<List<NodeLink>> AddOrUpdateNodeLinks(List<NodeLinkBody> newNodeLinks)
        {
            var links = new List<NodeLink>();

            foreach (var link in newNodeLinks)
            {
                links.Add(await AddOrUpdateNodeLink(link));
            }

            return links;
        }

        public async Task<List<Guid>?> GetChildren(Guid parentId, RelationType? relationType = null)
        {
            var query = _context.NodeLinks.Where(x => x.ParentId == parentId);

            if (relationType.HasValue)
            {
                query = query.Where(x => x.RelationType == relationType.Value);
            }

            return await query.Select(x => x.ChildId).ToListAsync();
        }

        public async Task<IEnumerable<Node>> GetNodes(Guid accountId, List<Guid>? rootIds = null)
        {
            IEnumerable<Node> nodes = await GetNodesTree(accountId, rootIds);

            return nodes;
        }

        public async Task<IEnumerable<Node>> GetNodesByTypes(Guid accountId, List<NodeType> nodeTypes)
        {
            IEnumerable<Node>? nodes = await GetNodesTree(accountId);

            if (nodeTypes != null && nodeTypes.Any())
                nodes = nodes.Where(x => nodeTypes.Contains(x.Type));

            return nodes;
        }

        public async Task<NodeBody?> GetNodeParent(Guid nodeId)
        {
            var nodeParent = (await _context.NodeLinks.Include(x => x.ParentNode).FirstOrDefaultAsync(x => x.ChildId == nodeId))?.ParentNode;

            return nodeParent?.ToNodeBody();
        }

        // изменения родителя ноды
        public async Task<NodeLinkBody?> ChangeNodeParent(Guid accountId, Guid nodeId, Guid newParentId, int position)
        {
            var userSubject = await _context.UserAccessSubjects.FirstOrDefaultAsync(x => x.AccountId == accountId);

            if (userSubject == null)
            {
                return null;
            }

            var nodeLink = await _context.NodeLinks.FirstOrDefaultAsync(x => x.ChildId == nodeId);

            if (nodeLink == null)
            {
                return null;
            }

            var oldScope = await _scopeRepository.GetNodeScopeAsync(nodeId);
            var newScope = await _scopeRepository.GetNodeScopeAsync(newParentId);

            var oldParentId = nodeLink.ParentId;

            nodeLink.ParentId = newParentId;
            nodeLink.Position = position;

            await _context.SaveChangesAsync();

            await RecalculateNodeLinkPositions(oldParentId);

            await ShiftPositionsAfter(newParentId, position, nodeLink.Id);

            await AddAccessLog(userSubject.Id, newScope.Id);
            await AddContentLog(newScope.Id, nodeId);

            if (oldScope.Id != newScope.Id)
            {
                await AddAccessLog(userSubject.Id, oldScope.Id);
                await AddContentLog(oldScope.Id, nodeId);
            }

            await _context.SaveChangesAsync();

            return nodeLink?.ToBody();
        }

        // изменения позиции ноды
        public async Task<NodeLinkBody?> ChangeNodePosition(Guid accountId, Guid nodeId, int newPosition)
        {
            var userSubject = await _context.UserAccessSubjects.FirstOrDefaultAsync(x => x.AccountId == accountId);

            if (userSubject == null)
            {
                _logger.LogWarning($"User subject not found for accountId: {accountId}");
                return null;
            }

            var nodeLink = await _context.NodeLinks.FirstOrDefaultAsync(x => x.ChildId == nodeId);

            if (nodeLink == null)
            {
                _logger.LogWarning($"Node link not found for nodeId: {nodeId}");
                return null;
            }


            await RecalculatePositions(nodeLink, newPosition);

            var scope = await _scopeRepository.GetNodeScopeAsync(nodeId);

            if (scope != null)
                await AddContentLog(scope.Id, nodeId);

            await _context.SaveChangesAsync();

            return nodeLink?.ToBody();
        }


        private async Task RecalculatePositions(NodeLink nodeLink, int newPosition)
        {
            var swapLink = await _context.NodeLinks.FirstOrDefaultAsync(x => x.ParentId == nodeLink.ParentId && x.Position == newPosition);

            var oldPosition = nodeLink.Position;

            if (swapLink != null)
            {
                swapLink.Position += newPosition > oldPosition ? -1 : 1;
            }

            nodeLink.Position = newPosition;

            await _context.SaveChangesAsync();

            if (Math.Abs(newPosition - oldPosition) > 1 && swapLink != null)
            {
                if (newPosition > oldPosition)
                {
                    await RecalculateNodeLinkPositionsBefore(nodeLink.ParentId, newPosition, swapLink.Id);
                }
                else
                {
                    await RecalculateNodeLinkPositionsAfter(nodeLink.ParentId, newPosition, swapLink.Id);
                }
            }

            await _context.SaveChangesAsync();
        }


        public async Task AddAccessLog(Guid subjectId, Guid nodeId)
        {
            _logger.LogInformation($"add access log for {nodeId}");

            var lastLog = await _context.AccessLogs.AsNoTracking().OrderByDescending(x => x.Seq).FirstOrDefaultAsync(x => x.ScopeId == nodeId);

            Permission permission = lastLog?.Permission ?? default;

            if (lastLog == null)
                permission = (await _context.AccessRules.FirstAsync(x => x.SubjectId == subjectId && x.NodeId == nodeId)).Permission;

            var newLog = new AccessLog() { SubjectId = subjectId, ScopeId = nodeId, Permission = permission, RulesRevision = lastLog?.RulesRevision ?? 0, GraphRevision = (lastLog?.GraphRevision ?? -1) + 1 };

            await _context.AccessLogs.AddAsync(newLog);
        }


        public async Task RecalculateNodeLinkPositions(Guid parentId)
        {
            var links = await _context.NodeLinks
                .Where(x => x.ParentId == parentId)
                .OrderBy(x => x.Position)
                .ToListAsync();
            for (int i = 0; i < links.Count; i++)
            {
                links[i].Position = i;
            }
            await _context.SaveChangesAsync();
        }



        public async Task RecalculateNodeLinkPositionsAfter(Guid parentId, int afterPosition, Guid ignoreId)
        {
            var links = await _context.NodeLinks
                .Where(x => x.Id != ignoreId && x.ParentId == parentId && x.Position > afterPosition)
                .OrderBy(x => x.Position)
                .ToListAsync();
            for (int i = 0; i < links.Count; i++)
            {
                links[i].Position += 1;
            }
            await _context.SaveChangesAsync();
        }



        public async Task ShiftPositionsAfter(Guid parentId, int afterPosition, Guid ignoreId)
        {
            var links = await _context.NodeLinks
                .Where(x => x.Id != ignoreId && x.ParentId == parentId && x.Position >= afterPosition)
                .OrderBy(x => x.Position)
                .ToListAsync();
            for (int i = 0; i < links.Count; i++)
            {
                links[i].Position += 1;
            }
            await _context.SaveChangesAsync();
        }



        public async Task RecalculateNodeLinkPositionsBefore(Guid parentId, int beforePosition, Guid ignoreId)
        {
            var links = await _context.NodeLinks
                .Where(x => x.Id != ignoreId && x.ParentId == parentId && x.Position < beforePosition)
                .OrderBy(x => x.Position)
                .ToListAsync();
            for (int i = 0; i < links.Count; i++)
            {
                links[i].Position = i;
            }
            await _context.SaveChangesAsync();
        }



        public async Task<ContentLog> AddContentLog(Guid scopeId, Guid nodeId, ActionType? action = null)
        {
            var lastEntityLog = await _context.ContentLogs.AsNoTracking().OrderByDescending(x => x.Seq).FirstOrDefaultAsync(x => x.EntityId == nodeId);
            var lastScopeLog = await _context.ContentLogs.AsNoTracking().OrderByDescending(x => x.Seq).FirstOrDefaultAsync(x => x.ScopeId == scopeId);

            ActionType actionType;

            if (action == null)
            {
                actionType = lastEntityLog == null ? ActionType.Create : ActionType.Update;
            }
            else
            {
                actionType = action.Value;
            }

            var newLog = new ContentLog(scopeId, nodeId, actionType, (lastScopeLog?.ScopeVersion ?? -1) + 1);

            return (await _context.ContentLogs.AddAsync(newLog)).Entity;
        }


        public async Task<ContentLog> AddInitialContentLog(Guid scopeId)
        {
            var lastScopeLog = await _context.ContentLogs.AsNoTracking().OrderByDescending(x => x.Seq).FirstOrDefaultAsync(x => x.ScopeId == scopeId);

            if (lastScopeLog != null) return lastScopeLog;

            var newLog = new ContentLog(scopeId, scopeId, ActionType.Create, (lastScopeLog?.ScopeVersion ?? -1) + 1);

            return (await _context.ContentLogs.AddAsync(newLog)).Entity;
        }


        public async Task<Node?> GetNode(Guid nodeId)
        {
            var node = await _context.Nodes.FirstOrDefaultAsync(x => x.Id == nodeId);

            return node;
        }

        public async Task<NodeLink?> GetNodeLink(Guid childId)
        {
            var nodeLink = await _context.NodeLinks.AsNoTracking().Include(x => x.ParentNode).Include(x => x.ChildNode).FirstOrDefaultAsync(x => x.ChildId == childId);

            return nodeLink;
        }

        public async Task<IEnumerable<Node>> GetNodesTree(Guid accountId, List<Guid>? rootNodeIds = null)
        {
            var userSubject = await _context.UserAccessSubjects.FirstOrDefaultAsync(x => x.AccountId == accountId);

            if (userSubject == null)
            {
                return Enumerable.Empty<Node>();
            }

            var query = _context.AccessRules
                .Where(x => x.SubjectId == userSubject.Id);

            if (rootNodeIds != null && rootNodeIds.Any())
                query = query.Where(x => rootNodeIds.Contains(x.NodeId));

            var rootIds = await query
                .Select(x => x.NodeId)
                .ToListAsync();

            if (!rootIds.Any())
                return Enumerable.Empty<Node>();

            var allNodeIds = new HashSet<Guid>(rootIds);
            var currentLevelIds = new HashSet<Guid>(rootIds);
            var allNodes = new List<Node>();

            var rootNodes = await _context.Nodes
                .Where(x => rootIds.Contains(x.Id))
                //.Include(x => x.Cursor)
                .AsNoTracking()
                .ToListAsync();

            allNodes.AddRange(rootNodes);

            for (var level = 0; level < 5 && currentLevelIds.Any(); level++)
            {
                var links = await _context.NodeLinks
                    .Where(x => currentLevelIds.Contains(x.ParentId) && x.ParentId != x.ChildId)
                    .Include(x => x.ParentNode)
                    //.ThenInclude(x => x.Cursor)
                    .Include(x => x.ChildNode)
                    //.ThenInclude(x => x.Cursor)
                    .AsNoTracking()
                    .ToListAsync();

                foreach (var link in links)
                {
                    allNodes.Add(link.ParentNode);
                    allNodes.Add(link.ChildNode);
                }

                var nextLevelIds = new HashSet<Guid>();
                foreach (var link in links)
                {
                    if (allNodeIds.Add(link.ChildId))
                    {
                        nextLevelIds.Add(link.ChildId);
                    }
                }

                currentLevelIds = nextLevelIds;
            }

            var nodeBodies = allNodes.Select(x => x.ToNodeBody());

            return allNodes.DistinctBy(x => x.Id).ToList();
        }




        public async Task<IEnumerable<EntityVersionBody>> GetNodesVersionsTree(Guid accountId, List<Guid>? rootNodeIds = null)
        {
            var userSubject = await _context.UserAccessSubjects
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.AccountId == accountId);

            if (userSubject == null)
                return Enumerable.Empty<EntityVersionBody>();

            var query = _context.AccessRules
                .AsNoTracking()
                .Where(x => x.SubjectId == userSubject.Id);

            if (rootNodeIds != null && rootNodeIds.Any())
                query = query.Where(x => rootNodeIds.Contains(x.NodeId));

            var rootIds = await query
                .Select(x => x.NodeId)
                .ToListAsync();

            if (rootIds.Count == 0)
                return Enumerable.Empty<EntityVersionBody>();

            var allNodeIds = new HashSet<Guid>(rootIds);
            var currentLevelIds = new HashSet<Guid>(rootIds);

            // Загружаем только Id и Version для всех нод, которые понадобятся
            var allNodes = new Dictionary<Guid, (Guid Id, long Version)>();

            var rootNodes = await _context.Nodes
                .AsNoTracking()
                .Where(x => rootIds.Contains(x.Id))
                .Select(x => new { x.Id, x.Version })
                .ToListAsync();

            foreach (var n in rootNodes)
                allNodes[n.Id] = (n.Id, n.Version);

            for (var level = 0; level < 5 && currentLevelIds.Count > 0; level++)
            {
                // Загружаем только Id связей, без Include
                var links = await _context.NodeLinks
                    .AsNoTracking()
                    .Where(x => currentLevelIds.Contains(x.ParentId) && x.ParentId != x.ChildId)
                    .Select(x => new { x.ParentId, x.ChildId })
                    .ToListAsync();

                var nextLevelIds = new HashSet<Guid>();
                foreach (var link in links)
                {
                    if (allNodeIds.Add(link.ChildId))
                        nextLevelIds.Add(link.ChildId);
                }

                if (nextLevelIds.Count > 0)
                {
                    var newNodes = await _context.Nodes
                        .AsNoTracking()
                        .Where(x => nextLevelIds.Contains(x.Id))
                        .Select(x => new { x.Id, x.Version })
                        .ToListAsync();

                    foreach (var n in newNodes)
                        allNodes[n.Id] = (n.Id, n.Version);
                }

                currentLevelIds = nextLevelIds;
            }

            return allNodes.Values
                .Select(x => new EntityVersionBody { EntityId = x.Id, Version = x.Version })
                .ToList();
        }
    }
}