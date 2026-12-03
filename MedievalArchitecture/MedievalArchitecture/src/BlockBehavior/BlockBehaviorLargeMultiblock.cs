using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;

namespace MedievalArchitecture
{
    /// <summary>
    /// Multiblock without the size limit of the vanilla behavior "Multiblock".
    ///
    /// Vanilla places dummy blocks game:multiblock-monolithic-{dx}-{dy}-{dz}, which only exist for offsets of at most 2
    /// from the controller (crash "Multiblocks are currently limited to 5x5x5" otherwise). This behavior places
    /// confession:archwaypart instead (class BlockGatePart, same system as gates): each part stores the offset to the
    /// controller in its block entity, so any size works and the controller can stay in the upper left corner.
    ///
    /// Same JSON properties as vanilla "Multiblock" (usually via propertiesByType):
    /// sizex, sizey, sizez and cposition {x, y, z} = position of the controller inside the size box.
    ///
    /// Works like vanilla: parts are placed in OnBlockPlaced and removed in OnBlockRemoved. That also covers
    /// replacing the controller with SetBlock (construction frame -> archway, archway -> window / door lintel):
    /// the old block removes its parts, the new one places its own.
    /// </summary>
    public class BlockBehaviorLargeMultiblock(Block block) : BlockBehavior(block)
    {
        public const string BehaviorName = "LargeMultiblock";

        /// <summary>IMPORTANT (savegame compatibility): block code of the parts, stored in worlds. Do not rename.</summary>
        public static readonly AssetLocation PartCode = new("confession", "archwaypart");

        private int sizeX = 1;
        private int sizeY = 1;
        private int sizeZ = 1;
        private int controllerX;
        private int controllerY;
        private int controllerZ;
        private Block? partBlock;

        public override void Initialize(JsonObject properties)
        {
            base.Initialize(properties);
            sizeX = Math.Max(1, properties["sizex"].AsInt(1));
            sizeY = Math.Max(1, properties["sizey"].AsInt(1));
            sizeZ = Math.Max(1, properties["sizez"].AsInt(1));
            JsonObject cposition = properties["cposition"];
            controllerX = cposition["x"].AsInt(0);
            controllerY = cposition["y"].AsInt(0);
            controllerZ = cposition["z"].AsInt(0);
        }

        public override void OnLoaded(ICoreAPI api)
        {
            base.OnLoaded(api);
            partBlock = api.World.GetBlock(PartCode);
            if (partBlock == null)
            {
                api.Logger.Error("[MedievalArchitecture] Block {0} not found, {1} cannot place its multiblock parts.", PartCode, block.Code);
            }
        }

        /// <summary>All part positions of the multiblock whose controller is at controllerPos (controller excluded).</summary>
        private IEnumerable<BlockPos> PartPositions(BlockPos controllerPos)
        {
            for (int dx = 0; dx < sizeX; dx++)
            {
                for (int dy = 0; dy < sizeY; dy++)
                {
                    for (int dz = 0; dz < sizeZ; dz++)
                    {
                        if (dx == controllerX && dy == controllerY && dz == controllerZ) continue;
                        yield return controllerPos.AddCopy(dx - controllerX, dy - controllerY, dz - controllerZ);
                    }
                }
            }
        }

        public override bool CanPlaceBlock(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, ref EnumHandling handling, ref string failureCode)
        {
            foreach (BlockPos pos in PartPositions(blockSel.Position))
            {
                if (pos.Y < 0 || pos.Y >= world.BlockAccessor.MapSizeY)
                {
                    handling = EnumHandling.PreventDefault;
                    failureCode = "notenoughspace";
                    return false;
                }

                if (!world.BlockAccessor.GetBlock(pos).IsReplacableBy(block))
                {
                    handling = EnumHandling.PreventDefault;
                    failureCode = "notenoughspace";
                    return false;
                }

                // Land claims: the multiblock can reach into a neighbouring claim (same check as gates)
                if (byPlayer != null && !world.Claims.TryAccess(byPlayer, pos, EnumBlockAccessFlags.BuildOrBreak))
                {
                    byPlayer.InventoryManager.ActiveHotbarSlot?.MarkDirty();
                    handling = EnumHandling.PreventDefault;
                    failureCode = "claimed";
                    return false;
                }
            }

            return true;
        }

        public override void OnBlockPlaced(IWorldAccessor world, BlockPos blockPos, ref EnumHandling handling)
        {
            handling = EnumHandling.PassThrough;
            if (partBlock == null) return;

            foreach (BlockPos pos in PartPositions(blockPos))
            {
                world.BlockAccessor.SetBlock(partBlock.Id, pos);

                BEGatePart? be = world.BlockAccessor.GetBlockEntity<BEGatePart>(pos);
                if (be == null)
                {
                    world.BlockAccessor.SpawnBlockEntity("GatePart", pos);
                    be = world.BlockAccessor.GetBlockEntity<BEGatePart>(pos);
                }

                if (be != null)
                {
                    be.SetOffsetToRoot(new Vec3i(blockPos.X - pos.X, blockPos.Y - pos.Y, blockPos.Z - pos.Z));
                }
                else
                {
                    world.Logger.Warning("[MedievalArchitecture] Could not create block entity for multiblock part at {0} ({1} at {2})", pos, block.Code, blockPos);
                }

                if (world.Side == EnumAppSide.Server) world.BlockAccessor.TriggerNeighbourBlockUpdate(pos);
            }
        }

        public override void OnBlockRemoved(IWorldAccessor world, BlockPos pos, ref EnumHandling handling)
        {
            handling = EnumHandling.PassThrough;

            foreach (BlockPos partPos in PartPositions(pos))
            {
                if (world.BlockAccessor.GetBlock(partPos) is not BlockGatePart) continue;

                // Only remove own parts. A part whose offset is not known yet (client, data not arrived) lies in
                // this footprint and is treated as own part, like vanilla treats every dummy there.
                BlockPos? rootPos = world.BlockAccessor.GetBlockEntity<BEGatePart>(partPos)?.RootPos;
                if (rootPos != null && !rootPos.Equals(pos)) continue;

                world.BlockAccessor.SetBlock(0, partPos);
                if (world.Side == EnumAppSide.Server) world.BlockAccessor.TriggerNeighbourBlockUpdate(partPos);
            }
        }
    }
}
