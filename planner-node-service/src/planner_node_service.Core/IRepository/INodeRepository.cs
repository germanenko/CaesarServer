using planner_client_package.Entities;
using planner_common_package.Enums;
using planner_node_service.Core.Entities.Models;

namespace planner_node_service.Core.IRepository
{
    public interface INodeRepository
    {
        Task<NodeLink> AddOrUpdateNodeLink(NodeLinkBody node);
        Task<List<NodeBody>> AddOrUpdateNodes(List<NodeBody> node);
        Task<List<NodeLink>> AddOrUpdateNodeLinks(List<NodeLinkBody> nodes);
        Task<NodeBody> AddOrUpdateScope(NodeBody node);
        Task<NodeBody> AddOrUpdateNode(NodeBody node);
        Task<bool> DeleteNode(Guid accountId, Guid nodeId);
        Task<List<Guid>?> GetChildren(Guid parentId, RelationType? relationType = null);
        Task<IEnumerable<Node>> GetNodesTree(Guid accountId, List<Guid>? rootIds = null);
        Task<IEnumerable<EntityVersionBody>> GetNodesVersionsTree(Guid accountId, List<Guid>? rootNodeIds = null);
        Task<NodeBody?> GetNodeParent(Guid nodeId);
        Task<NodeLinkBody?> ChangeNodeParent(Guid accountId, Guid nodeId, Guid newParentId, int position);
        Task<NodeLinkBody?> ChangeNodePosition(Guid accountId, Guid nodeId, int newPosition);
        Task<NodeLink?> GetNodeLink(Guid childId);
        Task<IEnumerable<Node>> GetNodes(Guid accountId, List<Guid>? rootIds = null);
        Task<IEnumerable<Node>> GetNodesByTypes(Guid accountId, List<NodeType> nodeTypes);
        Task<Node?> GetNode(Guid nodeId);
    }
}
