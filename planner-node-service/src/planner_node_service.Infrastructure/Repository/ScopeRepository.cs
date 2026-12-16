using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using planner_common_package.Enums;
using planner_node_service.Core.Entities.Models;
using planner_node_service.Core.IRepository;
using planner_node_service.Infrastructure.Data;
using System.Diagnostics;
using System.Security;
using static NpgsqlTypes.NpgsqlTsQuery;

namespace planner_node_service.Infrastructure.Repository
{
    public class ScopeRepository : IScopeRepository
    {
        private readonly NodeDbContext _context;
        private readonly ILogger<AccessRepository> _logger;

        public ScopeRepository(NodeDbContext context, ILogger<AccessRepository> logger)
        {
            _context = context;
            _logger = logger;
        }

        // Получение всех скоупов, к которым у аккаунта есть доступ
        public async Task<IEnumerable<Node>?> GetScopes(Guid accountId)
        {
            await ClearExcessSyncScopeAccess(accountId);

            //var syncScopesAccess = await _context.SyncScopeAccess.Where(x => x.AccountId == accountId && x.Permission > Permission.None).ToListAsync();

            //var scopeIds = syncScopesAccess.Select(x => x.ScopeId).ToList();

            //var scopes = await _context.Nodes.Where(x => scopeIds.Contains(x.Id)).ToListAsync();

            var scopes = await _context.Nodes
            .Where(x => _context.SyncScopeAccess
                .Any(a => a.AccountId == accountId
                       && a.Permission > Permission.None
                       && a.ScopeId == x.Id))
            .ToListAsync();

            return scopes;
        }


        public async Task<IEnumerable<Guid>?> GetScopesIds(Guid accountId)
        {
            var sw = Stopwatch.StartNew();

            await ClearExcessSyncScopeAccess(accountId);

            _logger.LogInformation($"ClearExcessSyncScopeAccess executed in {sw.ElapsedMilliseconds} ms");

            sw.Restart();

            //var syncScopesAccess = await _context.SyncScopeAccess.Where(x => x.AccountId == accountId && x.Permission > Permission.None).ToListAsync();

            //var scopeIds = syncScopesAccess.Select(x => x.ScopeId).ToList();

            //var scopes = await _context.Nodes.Where(x => scopeIds.Contains(x.Id)).ToListAsync();

            var scopes = await _context.Nodes
            .Where(x => _context.SyncScopeAccess
                .Any(a => a.AccountId == accountId
                       && a.Permission > Permission.None
                       && a.ScopeId == x.Id))
            .Select(x => x.Id)
            .ToListAsync();

            _logger.LogInformation($"Scopes collect for {sw.ElapsedMilliseconds} ms");

            sw.Stop();

            return scopes;
        }


        // Получение скоупа для ноды
        public async Task<Node?> GetNodeScopeAsync(Guid nodeId)
        {
            var currentNodeId = nodeId;

            var currentNode = await _context.Nodes.FirstAsync(x => x.Id == nodeId);

            if (currentNode.SyncKind == SyncKind.Scope)
                return currentNode;

            while (currentNodeId != Guid.Empty)
            {
                var parent = (await _context.NodeLinks.Include(x => x.ParentNode).AsNoTracking().FirstOrDefaultAsync(x => x.ChildId == currentNodeId))?.ParentNode;

                if (parent == null)
                    break;

                if (parent.SyncKind == SyncKind.Scope)
                {
                    return parent;
                }

                currentNodeId = parent.Id;
            }

            return null;
        }

        // Получение версии скоупа для ноды
        public async Task<ContentLog?> GetScopeVersionByChildNode(Guid nodeId)
        {
            var scope = await GetNodeScopeAsync(nodeId);

            if (scope == null)
                return null;

            var scopeVersion = await _context.ContentLogs.OrderByDescending(x => x.Seq).FirstOrDefaultAsync(x => x.ScopeId == scope.Id);

            return scopeVersion;
        }

        public async Task<AccessRule?> CheckScopeAccess(Guid accountId, Guid scopeId)
        {
            var userSubject = await _context.UserAccessSubjects.FirstOrDefaultAsync(x => x.AccountId == accountId);

            if (userSubject == null)
            {
                return null;
            }

            var scopeAccess = await _context.AccessRules.FirstOrDefaultAsync(x => x.NodeId == scopeId && x.SubjectId == userSubject.Id);
            if (scopeAccess != null)
            {
                return scopeAccess;
            }

            var currentNodeId = scopeId;

            var currentLevelIds = new HashSet<Guid> { scopeId };

            for (var level = 0; level < 5 && currentLevelIds.Any(); level++)
            {
                var links = await _context.NodeLinks
                    .Where(x => currentLevelIds.Contains(x.ParentId) && x.ParentId != x.ChildId)
                    .Include(x => x.ParentNode)
                    .Include(x => x.ChildNode)
                    .AsNoTracking()
                    .ToListAsync();

                var nextLevelIds = new HashSet<Guid>();
                foreach (var link in links)
                {
                    var access = await _context.AccessRules.FirstOrDefaultAsync(x => x.NodeId == link.ChildId && x.SubjectId == userSubject.Id);
                    if (access != null)
                    {
                        return access;
                    }

                    nextLevelIds.Add(link.ChildId);
                }

                currentLevelIds = nextLevelIds;
            }

            return null;
        }



        public async Task ClearExcessSyncScopeAccess(Guid accountId)
        {
            var sw = Stopwatch.StartNew();

            var userSubject = await _context.UserAccessSubjects
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.AccountId == accountId);

            _logger.LogInformation($"1. userSubject: {sw.ElapsedMilliseconds}ms"); sw.Restart();

            if (userSubject == null)
            {
                return;
            }

            // Получение всех правил доступа для данного субъекта
            var ruleNodeIds = await _context.AccessRules.AsNoTracking().Where(x => x.SubjectId == userSubject.Id).Select(x => x.NodeId).ToListAsync();
            _logger.LogInformation($"2. ruleNodeIds ({ruleNodeIds.Count}): {sw.ElapsedMilliseconds}ms"); sw.Restart();

            if (ruleNodeIds.Count == 0)
            {
                // Нет правил — удаляем все SyncScopeAccess для аккаунта
                var allExcess = await _context.SyncScopeAccess
                    .Where(x => x.AccountId == accountId)
                    .ToListAsync();
                _context.SyncScopeAccess.RemoveRange(allExcess);
                await _context.SaveChangesAsync();
                return;
            }

            var scopeIds = await GetNodeScopeIdsAsync(ruleNodeIds);
            _logger.LogInformation($"3. scopeIds ({scopeIds.Count}): {sw.ElapsedMilliseconds}ms"); sw.Restart();

            var scopes = new List<Node>();


            // Получение последних логов доступа для каждого Scope
            var lastLogs = await _context.AccessLogs
                .AsNoTracking()
                .Where(x => scopeIds.Contains(x.ScopeId))
                .GroupBy(x => x.ScopeId)
                .Select(g => new
                {
                    ScopeId = g.Key,
                    LastLog = g.OrderByDescending(x => x.Seq).First()
                })
                .ToListAsync();

            _logger.LogInformation($"4. lastLogs: {sw.ElapsedMilliseconds}ms"); sw.Restart();

            var lastLogByScope = lastLogs.ToDictionary(x => x.ScopeId, x => x.LastLog);

            var existingSyncScopes = await _context.SyncScopeAccess
                .Where(x => x.AccountId == accountId)
                .ToListAsync();
            _logger.LogInformation($"5. existingSyncScopes: {sw.ElapsedMilliseconds}ms"); sw.Restart();

            var existingByScope = existingSyncScopes.ToDictionary(x => x.ScopeId);

            var excess = existingSyncScopes
                .Where(x => !scopeIds.Contains(x.ScopeId))
                .ToList();

            _context.SyncScopeAccess.RemoveRange(excess);

            var accessByScope = await GetScopeAccessBatchAsync(userSubject.Id, scopeIds);
            _logger.LogInformation($"6. accessByScope: {sw.ElapsedMilliseconds}ms"); sw.Restart();

            foreach (var scopeId in scopeIds)
            {
                lastLogByScope.TryGetValue(scopeId, out var log);
                existingByScope.TryGetValue(scopeId, out var cache);
                accessByScope.TryGetValue(scopeId, out var access);

                var permission = Permission.Meta;

                if (log != null)
                {
                    if (access != null && log.ScopeId == access.ScopeId)
                        permission = access.Permission;
                    else
                        permission = Permission.Meta;

                    if (cache != null)
                    {
                        if (cache.GraphRevisionUsed < log.GraphRevision ||
                            cache.RulesRevisionUsed < log.RulesRevision)
                        {
                            cache.Permission = permission;
                            cache.RulesRevisionUsed = log.RulesRevision;
                            cache.GraphRevisionUsed = log.GraphRevision;
                        }
                    }
                    else
                    {
                        _context.SyncScopeAccess.Add(new SyncScopeAccess
                        {
                            AccountId = accountId,
                            ScopeId = log.ScopeId,
                            Permission = permission,
                            GraphRevisionUsed = log.GraphRevision,
                            RulesRevisionUsed = log.RulesRevision
                        });
                    }
                }
                else if (cache == null)
                {
                    _context.SyncScopeAccess.Add(new SyncScopeAccess
                    {
                        AccountId = accountId,
                        ScopeId = scopeId,
                        Permission = permission,
                        GraphRevisionUsed = 0,
                        RulesRevisionUsed = 0
                    });
                }
            }

            await _context.SaveChangesAsync();
            _logger.LogInformation($"7. SaveChangesAsync: {sw.ElapsedMilliseconds}ms"); sw.Restart();
        }

        private async Task<List<Guid>> GetNodeScopeIdsAsync(List<Guid> nodeIds)
        {
            if (nodeIds == null || nodeIds.Count == 0)
                return new List<Guid>();

            var nodeKindMap = new Dictionary<Guid, SyncKind>();
            var parentMap = new Dictionary<Guid, Guid>();

            var frontier = new HashSet<Guid>(nodeIds);
            var visited = new HashSet<Guid>();

            // Поднимаемся уровнями, пока есть новые ноды
            while (frontier.Count > 0)
            {
                var current = frontier.Where(id => visited.Add(id)).ToList();
                if (current.Count == 0) break;

                var nodes = await _context.Nodes
                    .AsNoTracking()
                    .Where(x => current.Contains(x.Id))
                    .Select(x => new { x.Id, x.SyncKind })
                    .ToListAsync();

                foreach (var n in nodes)
                    nodeKindMap[n.Id] = n.SyncKind;

                // Если все текущие — Scope, дальше не идём
                if (nodes.All(n => n.SyncKind == SyncKind.Scope))
                    break;

                var links = await _context.NodeLinks
                    .AsNoTracking()
                    .Where(x => current.Contains(x.ChildId))
                    .Select(x => new { x.ChildId, x.ParentId })
                    .ToListAsync();

                foreach (var l in links)
                    parentMap[l.ChildId] = l.ParentId;

                frontier = new HashSet<Guid>(links.Select(l => l.ParentId).Where(id => id != Guid.Empty));
            }

            var result = new HashSet<Guid>();
            foreach (var nodeId in nodeIds)
            {
                var currentId = nodeId;
                var localVisited = new HashSet<Guid>();
                while (currentId != Guid.Empty && localVisited.Add(currentId))
                {
                    if (nodeKindMap.TryGetValue(currentId, out var kind) && kind == SyncKind.Scope)
                    {
                        result.Add(currentId);
                        break;
                    }
                    if (!parentMap.TryGetValue(currentId, out var parentId) || parentId == Guid.Empty)
                        break;
                    currentId = parentId;
                }
            }

            return result.ToList();
        }

        private record ScopeAccessInfo(Guid ScopeId, Permission Permission);
        private async Task<Dictionary<Guid, ScopeAccessInfo>> GetScopeAccessBatchAsync(
            Guid userSubjectId, List<Guid> scopeIds)
        {
            // Замените на реальный запрос, который возвращает Permission и NodeId
            // для всех scopeIds сразу
            var rules = await _context.AccessRules
                .AsNoTracking()
                .Where(x => x.SubjectId == userSubjectId && scopeIds.Contains(x.NodeId))
                .Select(x => new { x.NodeId, x.Permission })
                .ToListAsync();

            return rules.ToDictionary(x => x.NodeId, x => new ScopeAccessInfo(
                x.NodeId,
                x.Permission
            ));
        }
    }
}
