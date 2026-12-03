using AttributeRenderingLibrary;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;

namespace MedievalArchitecture
{
    /// <summary>
    /// Barrel vaults (F15): an archway hides the rim stones on a side when an archway with the same profile and the same
    /// orientation sits directly on that side. North/south archways look north and south, east/west archways look east
    /// and west (the axis in which an archway is one block deep). Both sides are handled independently.
    /// <para>
    /// The shapes face north; the south side faces the player ("front") and uses the texture codes "rimS" and "plasterS",
    /// the north side ("back") uses "rim" and "plaster". After rotating the shape by "side", the front lies in the direction
    /// opposite to "side" and the back in the direction of "side".
    /// </para>
    /// The state is the ARL attribute "rimhidden" ("front", "back" or "both"; missing = both sides visible);
    /// the block JSON maps it to the invisible texture. Only the server decides (no textures needed),
    /// the client gets the attribute with the block entity data.
    /// <para>
    /// Properties in "entityBehaviors" of the block JSON:<br/>
    /// "profile": shape profile, neighbours must have the same one, e.g. "arch-m-b" or "arch-s-{style}"<br/>
    /// "canHideRim": this block may hide its rim (default false: windows and lintels only count as neighbours)<br/>
    /// "canHideRimStyles": optional list of styles that may hide their rim (arch_small: only "b")
    /// </para>
    /// The feature is switched on by the block attribute "vaultsEnabled" (ConfigLib setting ENABLE_VAULT).
    /// When it is off, archways show their rim again as soon as they are loaded.
    /// </summary>
    public class BEBehaviorArchwayVault(BlockEntity blockentity) : BlockEntityBehavior(blockentity)
    {
        /// <summary>Name under which this behavior is registered and used in the block JSON.</summary>
        public const string BehaviorName = "ArchwayVault";
        /// <summary>ARL attribute saved in the block entity. Do not rename (savegame compatibility).</summary>
        public const string RimHiddenAttribute = "rimhidden";
        /// <summary>Values of "rimhidden". Do not rename (savegame compatibility).</summary>
        public const string HiddenFront = "front";
        public const string HiddenBack = "back";
        public const string HiddenBoth = "both";
        /// <summary>Value of the first test builds (both sides hidden). Replaced by the next check.</summary>
        private const string LegacyHiddenBoth = "true";

        /// <summary>Block attribute, patched by ConfigLib (setting ENABLE_VAULT).</summary>
        private const string EnabledAttribute = "vaultsEnabled";
        private const string StyleAttribute = "style";
        private const string SideVariant = "side";

        /// <summary>Same delay as the legacy fill conversion: the block entity is loaded and its materials are set.</summary>
        private const int InitDelayMs = 500;
        /// <summary>Delay after removal, so that the neighbours no longer see the removed block.</summary>
        private const int RemovedDelayMs = 50;

        private enum NeighbourState
        {
            /// <summary>No matching finished archway.</summary>
            Missing,
            /// <summary>Matching finished archway (same profile and orientation).</summary>
            Present,
            /// <summary>The chunk is not loaded: keep the current state of this side.</summary>
            Unknown
        }

        public override void Initialize(ICoreAPI api, JsonObject properties)
        {
            base.Initialize(api, properties);
            if (api.Side != EnumAppSide.Server) return;

            // Runs for every new block entity: chunk loaded, placed by a player, finished from the frame,
            // replaced by the archway with glass or lintel. A moment later, so that the materials are set
            // and the block entity is not marked dirty while its chunk is still being loaded.
            Blockentity.RegisterDelayedCallback(_ =>
            {
                UpdateRimHidden();
                UpdateNeighbours(Api, Pos, Block);
            }, InitDelayMs);
        }

        public override void OnBlockRemoved()
        {
            base.OnBlockRemoved();
            if (Api == null || Api.Side != EnumAppSide.Server) return;

            // Callbacks of this block entity are cancelled on removal, so use a world callback.
            ICoreAPI api = Api;
            BlockPos pos = Pos.Copy();
            Block block = Block;
            api.World.RegisterCallback(_ => UpdateNeighbours(api, pos, block), RemovedDelayMs);
        }

        /// <summary>
        /// Server: shows or hides the rim of this archway on each side. Does not update the neighbours (no chain reaction).
        /// Marks the block entity dirty only if the state changes.
        /// </summary>
        public void UpdateRimHidden()
        {
            if (Api == null || Api.Side != EnumAppSide.Server) return;

            Variants? variants = GetVariants(Blockentity);
            if (variants == null) return;

            string? current = variants.Get(RimHiddenAttribute);
            ParseHidden(current, out bool frontHidden, out bool backHidden);

            if (CanHideHere(variants, out string? profile, out BlockFacing? facing))
            {
                // Front = south side of the shape = opposite to "side"; back = north side of the shape = direction of "side".
                frontHidden = HideSide(GetNeighbourState(Pos.AddCopy(facing!.Opposite), profile!), frontHidden);
                backHidden = HideSide(GetNeighbourState(Pos.AddCopy(facing), profile!), backHidden);
            }
            else
            {
                frontHidden = backHidden = false;
            }

            string? wanted = ToValue(frontHidden, backHidden);
            if (wanted == current) return;

            if (wanted == null) variants.RemoveKeys(RimHiddenAttribute);
            else variants.Set(RimHiddenAttribute, wanted);

            Blockentity.MarkDirty(true);
            Api.Logger.VerboseDebug("[MedievalArchitecture] Archway at {0} ({1}): hidden rim {2}.", Pos, Block?.Code, wanted ?? "none");
        }

        /// <summary>True if this archway may hide its rim at all: setting on, allowed block and style, registry fill, known profile and orientation.</summary>
        private bool CanHideHere(Variants variants, out string? profile, out BlockFacing? facing)
        {
            profile = null;
            facing = null;
            if (Block?.Attributes?[EnabledAttribute].AsBool(false) != true) return false;
            if (!CanHideRim(Block, variants)) return false;
            // Only archways of the material registry: old archways without "fill" have no invisible texture entries.
            if (string.IsNullOrEmpty(variants.Get(ArchwayMaterialRegistry.FillAttribute))) return false;

            profile = GetProfile(Block, variants);
            facing = GetFacing(Block);
            return profile != null && facing != null;
        }

        private static bool HideSide(NeighbourState state, bool currentlyHidden)
        {
            return state switch
            {
                NeighbourState.Present => true,
                NeighbourState.Missing => false,
                _ => currentlyHidden
            };
        }

        private static void ParseHidden(string? value, out bool front, out bool back)
        {
            bool both = value == HiddenBoth || value == LegacyHiddenBoth;
            front = both || value == HiddenFront;
            back = both || value == HiddenBack;
        }

        /// <returns>Value of "rimhidden", or null if both sides are visible (attribute removed).</returns>
        private static string? ToValue(bool front, bool back)
        {
            if (front && back) return HiddenBoth;
            if (front) return HiddenFront;
            if (back) return HiddenBack;
            return null;
        }

        /// <summary>
        /// The block entity sits at the control block. Archways of the same size and orientation have the same offset
        /// to their control block, so the control block of a neighbour is exactly one block away.
        /// </summary>
        private NeighbourState GetNeighbourState(BlockPos pos, string profile)
        {
            IBlockAccessor blockAccessor = Api.World.BlockAccessor;
            if (blockAccessor.GetChunkAtBlockPos(pos) == null) return NeighbourState.Unknown;

            BlockEntity? be = blockAccessor.GetBlockEntity(pos);
            Variants? variants = GetVariants(be);
            if (be?.Block == null || variants == null) return NeighbourState.Missing;

            // Same orientation only: alternating orientation keeps the rims (visible transverse arches).
            if (be.Block.Variant?[SideVariant] != Block.Variant?[SideVariant]) return NeighbourState.Missing;
            if (GetProfile(be.Block, variants) != profile) return NeighbourState.Missing;
            if (!IsFinished(variants)) return NeighbourState.Missing;

            return NeighbourState.Present;
        }

        /// <summary>Server: lets the two neighbours on the axis of the given archway check their rim again.</summary>
        private static void UpdateNeighbours(ICoreAPI api, BlockPos pos, Block? block)
        {
            BlockFacing? facing = block == null ? null : GetFacing(block);
            if (facing == null) return;

            foreach (BlockFacing direction in new[] { facing, facing.Opposite })
            {
                api.World.BlockAccessor.GetBlockEntity(pos.AddCopy(direction))?.GetBehavior<BEBehaviorArchwayVault>()?.UpdateRimHidden();
            }
        }

        private static Variants? GetVariants(BlockEntity? be)
        {
            return be?.GetBehavior<BlockEntityBehaviorShapeTexturesFromAttributes>()?.Variants;
        }

        private static BlockFacing? GetFacing(Block block)
        {
            string? side = block.Variant?[SideVariant];
            return string.IsNullOrEmpty(side) ? null : BlockFacing.FromCode(side);
        }

        /// <summary>Properties of this behavior, read from the block type (works for neighbours that are not initialized yet).</summary>
        private static JsonObject? GetProperties(Block block)
        {
            return block.BlockEntityBehaviors?.FirstOrDefault(behavior => behavior.Name == BehaviorName)?.properties;
        }

        /// <summary>Profile with placeholders replaced by the archway's attributes (e.g. "{style}"), or null.</summary>
        private static string? GetProfile(Block block, Variants variants)
        {
            string? profile = GetProperties(block)?["profile"].AsString();
            if (string.IsNullOrEmpty(profile)) return null;

            profile = variants.ReplacePlaceholders(profile);
            return profile.Contains('{') ? null : profile;
        }

        private static bool CanHideRim(Block block, Variants variants)
        {
            JsonObject? properties = GetProperties(block);
            if (properties == null || !properties["canHideRim"].AsBool(false)) return false;

            string?[]? styles = properties["canHideRimStyles"].AsArray<string>();
            return styles == null || styles.Contains(variants.Get(StyleAttribute));
        }

        private static bool IsFinished(Variants variants)
        {
            return ArchwayMaterialRegistry.IsFinishedArchway(
                variants.Get(ArchwayMaterialRegistry.FillAttribute),
                variants.Get(ArchwayMaterialRegistry.LegacyFillAttribute));
        }
    }
}
