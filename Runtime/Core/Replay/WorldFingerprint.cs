using System;
using System.Linq;
using System.Text;

namespace Mosaic.Core
{
    /// <summary>
    /// Text dump of a world and its short hash, to compare a recording with its replay.
    /// </summary>
    public static class WorldFingerprint
    {
        public static string Describe(World world) => Describe(world, null, includeOwnership: true);

        private static string Describe(World world, Func<EntityId, IModel, string> describeComponent, bool includeOwnership)
        {
            var text = new StringBuilder();
            foreach (var id in world.Entities.OrderBy(id => id.Index))
            {
                text.Append(id).Append('\n');
                if (includeOwnership)
                {
                    var children = world.Ownership.ChildrenOf(id);
                    if (children.Count != 0)
                        text.Append("  Owns(").Append(string.Join(", ", children)).Append(")\n");
                }
                foreach (var component in world.GetAll(id).OrderBy(component => component.GetType().FullName))
                    text.Append("  ").Append(describeComponent == null
                        ? TraceFormat.Of(component)
                        : describeComponent(id, component)).Append('\n');
            }

            return text.ToString();
        }

        public static string Of(World world) => Of(world, null, includeOwnership: true);

        /// <summary>Allows a game to compare against a fingerprint written with an earlier model format.</summary>
        public static string Of(World world, Func<EntityId, IModel, string> describeComponent, bool includeOwnership)
        {
            var hash = 14695981039346656037UL;
            foreach (var symbol in Describe(world, describeComponent, includeOwnership))
            {
                hash ^= symbol;
                hash *= 1099511628211UL;
            }

            return hash.ToString("x16");
        }
    }
}
