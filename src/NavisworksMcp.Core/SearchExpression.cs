#nullable enable
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace NavisworksMcp.Core
{
    /// <summary>
    /// A search expression: either a branch (all / any / not) or a leaf condition.
    /// </summary>
    public class SearchNode
    {
        [Description("Branch: every child must match (AND).")]
        public List<SearchNode>? All { get; set; }
        [Description("Branch: at least one child must match (OR).")]
        public List<SearchNode>? Any { get; set; }
        [Description("Branch: the child must not match.")]
        public SearchNode? Not { get; set; }

        [Description("Leaf: property category as shown in the Properties window, e.g. 'Item', 'Element'.")]
        public string? Category { get; set; }
        [Description("Leaf: property name as shown in the Properties window, e.g. 'Type'. Omit only for op has_category.")]
        public string? Property { get; set; }
        [Description("Leaf operator: equals, not_equals, contains, not_contains, begins_with, not_begins_with, ends_with, not_ends_with, wildcard, not_wildcard, greater_than, greater_or_equal, less_than, less_or_equal, has_property, not_has_property, has_category, not_has_category.")]
        public string? Op { get; set; }
        [Description("Leaf: value to compare with, as text. It is converted to the property's own data type.")]
        public string? Value { get; set; }
        [Description("Leaf: match case. Default false.")]
        public bool CaseSensitive { get; set; }
        [Description("Leaf: treat category and property as internal API names instead of display names. Default false.")]
        public bool InternalNames { get; set; }

        public SearchNode CloneLeaf(string op) => new SearchNode
        {
            Category = Category, Property = Property, Op = op, Value = Value,
            CaseSensitive = CaseSensitive, InternalNames = InternalNames
        };
    }

    /// <summary>
    /// Navisworks searches are a flat list of groups: conditions in a group are ANDed and groups are ORed.
    /// This turns any nested expression into that shape (disjunctive normal form).
    /// </summary>
    public static class SearchNormalizer
    {
        public const int MaxConditions = 500;

        // Each operator and its exact complement.
        private static readonly Dictionary<string, string> Complement = BuildComplements();

        private static Dictionary<string, string> BuildComplements()
        {
            var map = new Dictionary<string, string>();
            foreach (var op in new[] { "equals", "contains", "begins_with", "ends_with", "wildcard", "has_property", "has_category" })
            {
                map[op] = "not_" + op;
                map["not_" + op] = op;
            }
            map["greater_than"] = "less_or_equal"; map["less_or_equal"] = "greater_than";
            map["less_than"] = "greater_or_equal"; map["greater_or_equal"] = "less_than";
            return map;
        }

        public static IEnumerable<string> Operators => Complement.Keys;

        /// <summary>True for operators that reject a value the item has, as opposed to testing existence.</summary>
        public static bool IsNegatedValueTest(string op) =>
            op.StartsWith("not_") && op != "not_has_property" && op != "not_has_category";

        /// <param name="requirePropertyForNegatives">
        /// Navisworks also matches items that lack the property altogether when a condition is negated.
        /// When true, a has_property condition is added so that "Type is not X" only returns items that have a Type.
        /// </param>
        public static List<List<SearchNode>> Normalize(SearchNode root, bool requirePropertyForNegatives = true)
        {
            var groups = Expand(root, false, "search");
            foreach (var group in groups)
            {
                if (!requirePropertyForNegatives) break;
                foreach (var leaf in group.Where(l => IsNegatedValueTest(l.Op!)).ToList())
                {
                    bool covered = group.Any(o => o.Category == leaf.Category && o.Property == leaf.Property
                        && o.InternalNames == leaf.InternalNames && !o.Op!.StartsWith("not_"));
                    if (!covered) group.Insert(0, leaf.CloneLeaf("has_property"));
                }
            }
            if (groups.Sum(g => g.Count) > MaxConditions) throw TooLarge();
            return groups;
        }

        private static BridgeException TooLarge() => BridgeException.Invalid(
            "The expression expands to more than " + MaxConditions + " Navisworks conditions. Split it into several search sets.");

        private static List<List<SearchNode>> Expand(SearchNode node, bool negate, string path)
        {
            int kinds = (node.All != null ? 1 : 0) + (node.Any != null ? 1 : 0) + (node.Not != null ? 1 : 0) + (node.Op != null ? 1 : 0);
            if (kinds != 1)
                throw BridgeException.Invalid(path + ": specify exactly one of all, any, not, or a condition with op.");

            if (node.Not != null) return Expand(node.Not, !negate, path + ".not");
            if (node.Op != null) return new List<List<SearchNode>> { new List<SearchNode> { Leaf(node, negate, path) } };

            var children = node.All ?? node.Any!;
            string label = node.All != null ? "all" : "any";
            if (children.Count == 0) throw BridgeException.Invalid(path + "." + label + " must not be empty.");
            var expanded = children.Select((c, i) => Expand(c, negate, path + "." + label + "[" + i + "]")).ToList();

            // De Morgan: a negated AND is an OR of negated children, and the reverse.
            bool isAnd = (node.All != null) != negate;
            if (!isAnd) return expanded.SelectMany(g => g).ToList();

            var product = new List<List<SearchNode>> { new List<SearchNode>() };
            foreach (var child in expanded)
            {
                if ((long)product.Count * child.Count > MaxConditions) throw TooLarge();
                product = product.SelectMany(left => child.Select(right => left.Concat(right).ToList())).ToList();
            }
            return product;
        }

        private static SearchNode Leaf(SearchNode node, bool negate, string path)
        {
            string op = node.Op!.Trim().ToLowerInvariant();
            if (!Complement.TryGetValue(op, out var opposite))
                throw BridgeException.Invalid(path + ": unknown op '" + node.Op + "'. Use one of: " + string.Join(", ", Operators.OrderBy(o => o)) + ".");
            if (string.IsNullOrWhiteSpace(node.Category))
                throw BridgeException.Invalid(path + ": category is required.");
            bool categoryOnly = op.EndsWith("has_category");
            if (!categoryOnly && string.IsNullOrWhiteSpace(node.Property))
                throw BridgeException.Invalid(path + ": property is required for op '" + op + "'.");
            if (!categoryOnly && !op.EndsWith("has_property") && node.Value == null)
                throw BridgeException.Invalid(path + ": value is required for op '" + op + "'.");
            if ((op.EndsWith("begins_with") || op.EndsWith("ends_with")) && node.Value!.IndexOfAny(new[] { '*', '?' }) >= 0)
                throw BridgeException.Invalid(path + ": begins_with and ends_with use Navisworks wildcards, so the value cannot contain * or ?.");
            return node.CloneLeaf(negate ? opposite : op);
        }
    }
}
