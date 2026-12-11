using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using Godot;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Orbs;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Debug.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu;
using MegaCrit.Sts2.Core.Nodes.Ftue;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardLibrary;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.FeedbackScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.InspectScreens;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Bestiary;
using MegaCrit.Sts2.Core.Nodes.Screens.PotionLab;
using MegaCrit.Sts2.Core.Nodes.Screens.RelicCollection;
using MegaCrit.Sts2.Core.Nodes.Screens.RunHistoryScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Nodes.Screens.Settings;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Nodes.Screens.StatsScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.Timeline;
using MegaCrit.Sts2.Core.Nodes.Screens.Timeline.UnlockScreens;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using MegaCrit.Sts2.Core.Timeline;
using MegaCrit.Sts2.Core.ValueProps;
using MegaCrit.Sts2.addons.mega_text;
using STS2AIAgent.Agent;
using STS2AIAgent.Config;
using STS2AIAgent.Localization;
using STS2AIAgent.Multiplayer;

namespace STS2AIAgent.Game;

/// <summary>
/// The <c>end_turn_will_kill_player</c> question: what happens to the player between the moment they
/// stop acting and the moment they may act again.
/// </summary>
/// <remarks>
/// This was the tail of <c>BuildCombatPayload</c> inside <c>GameStateService.Combat.cs</c> until
/// 2026-09-22, when adding damage-over-time risks pushed that file past its 1000-line budget. The
/// budget asks for a move rather than a raise, and the concern stands on its own: the intent sum, the
/// Sandpit countdown and the two damage-over-time powers are all answers to one question, and the
/// next risk source has an obvious place to land.
/// </remarks>
internal static partial class GameStateService
{
    private static CombatLethalRiskPayload[] BuildCombatLethalRiskPayloads(
        Creature playerCreature,
        CombatPlayerPayload player,
        CombatEnemyPayload[] enemies)
    {
        var risks = new List<CombatLethalRiskPayload>();
        var frostOrbBlock = ReadEndOfTurnOrbEffects(playerCreature.CombatState, playerCreature.Player).OrbBlock;
        var effectiveBlock = Math.Max(0, player.block) + frostOrbBlock;
        var incomingDamage = enemies
            .Where(enemy => enemy.is_alive)
            .SelectMany(enemy => enemy.intents)
            .Sum(intent => Math.Max(0, intent.total_damage.GetValueOrDefault()));

        if (incomingDamage > 0)
        {
            var damageAfterBlock = Math.Max(0, incomingDamage - effectiveBlock);
            if (damageAfterBlock >= player.current_hp)
            {
                risks.Add(new CombatLethalRiskPayload
                {
                    risk_id = "incoming_damage",
                    source = "enemy_intents",
                    will_kill_player = true,
                    reason = "Enemy intent damage after current block (including end-of-turn Frost orb passive block) is at least current HP.",
                    incoming_damage = incomingDamage,
                    damage_after_block = damageAfterBlock,
                    player_hp = player.current_hp,
                    player_block = effectiveBlock
                });
            }
        }

        // In v0.111.0 the OWNER is The Insatiable; Target is the affected player.
        // Checking player.powers missed every real Sandpit, and checking all enemy
        // counters without Target would falsely stop a different co-op player.
        var sandpits = playerCreature.CombatState?.Enemies
            .Where(enemy => !enemy.IsDead)
            .SelectMany(enemy => enemy.Powers.OfType<SandpitPower>())
            .Where(power => power.Target == playerCreature) ?? Enumerable.Empty<SandpitPower>();
        foreach (var power in sandpits)
        {
            if (power.Amount > 1)
            {
                continue;
            }

            risks.Add(new CombatLethalRiskPayload
            {
                risk_id = "sandpit_countdown",
                source = "enemy_power_targeting_local_player",
                will_kill_player = true,
                reason = "SANDPIT_POWER is at or below 1; ending turn is treated as lethal unless the boss dies first or Frantic Escape has already raised the counter.",
                player_hp = player.current_hp,
                player_block = player.block,
                power_id = power.Id.Entry,
                power_amount = power.Amount
            });
        }

        // Damage that lands after the player has stopped acting, which the intent sum above cannot see.
        // Poison resolves at the start of the player's OWN next turn and is Unblockable, so no amount
        // of block saves it and it lands before a card can be played; Constrict resolves when the
        // player's own turn ends and is only blockable. strategy.md tells a model to trust
        // end_turn_will_kill_player, so both have to be in it -- they were the way a run ended with
        // the flag still false. Read live rather than from the payload because the exact poison total
        // (Accelerant multiplies the trigger count, every damage modifier applies) only exists on the
        // model.
        var blockablePowerDamage = 0;
        var unblockablePowerDamage = 0;
        foreach (var power in playerCreature.Powers)
        {
            // Player-side Doom resolves after turn-end orb passives, if the fight is still going.
            if (power is DoomPower doom
                && SafeReadNullableInt(() => doom.Amount) is int doomAmount
                && doomAmount >= player.current_hp
                && !LastEnemyDiesToLightning(playerCreature))
            {
                risks.Add(new CombatLethalRiskPayload
                {
                    risk_id = "doom_turn_end",
                    source = "player_power",
                    will_kill_player = true,
                    reason = "Doom kills you at the end of your own turn once its amount is at least your current HP. Block does not count.",
                    player_hp = player.current_hp,
                    player_block = player.block,
                    power_id = SafeReadString(() => doom.Id.Entry),
                    power_amount = SafeReadNullableInt(() => doom.Amount)
                });
                continue;
            }

            var blockable = power is ConstrictPower or MagicBombPower;
            var riskId = power switch
            {
                PoisonPower => "poison_next_turn",
                ConstrictPower => "constrict_turn_end",
                MagicBombPower => "magic_bomb_turn_end",
                _ => null
            };
            var damage = power switch
            {
                PoisonPower poison => SafeReadNullableInt(() => poison.CalculateTotalDamageNextTurn()),
                ConstrictPower constrict => SafeReadNullableInt(() => constrict.Amount),
                // AfterSideTurnEnd deals ValueProp.Unpowered (blockable) damage to Owner only while Applier is alive.
                // The player-played bomb is deliberately absent: it damages enemies, not the player who played it.
                MagicBombPower magicBomb => magicBomb.Applier is { IsDead: false } ? SafeReadNullableInt(() => magicBomb.Amount) : null,
                _ => null
            };
            if (riskId != null && damage is > 0)
            {
                if (blockable)
                {
                    blockablePowerDamage += damage.Value;
                }
                else
                {
                    unblockablePowerDamage += damage.Value;
                }
            }

            var damageAfterBlock = blockable
                ? Math.Max(0, damage.GetValueOrDefault() - effectiveBlock)
                : damage.GetValueOrDefault();
            if (riskId == null || damage is not > 0 || damageAfterBlock < player.current_hp)
            {
                continue;
            }

            risks.Add(new CombatLethalRiskPayload
            {
                risk_id = riskId,
                source = "player_power",
                will_kill_player = true,
                reason = power switch
                {
                    ConstrictPower => "Constrict damages you when your own turn ends; current block does not cover it.",
                    MagicBombPower => "Magic Bomb damages you after your own turn ends; current block does not cover it.",
                    _ => "Poison resolves at the start of your next turn and ignores block, so it lands before you can play another card; ending the fight this turn avoids it."
                },
                incoming_damage = damage,
                damage_after_block = damageAfterBlock,
                player_hp = player.current_hp,
                player_block = blockable ? effectiveBlock : player.block,
                power_id = SafeReadString(() => power.Id.Entry),
                power_amount = SafeReadNullableInt(() => power.Amount)
            });
        }

        // Combined damage across enemy intents and end-of-turn/next-turn powers: block only absorbs
        // blockable sources once, so non-lethal individual sources can still be lethal together.
        var combinedTotal = incomingDamage + blockablePowerDamage + unblockablePowerDamage;
        var combinedAfterBlock = Math.Max(0, incomingDamage + blockablePowerDamage - effectiveBlock) + unblockablePowerDamage;
        if (risks.Count == 0 && combinedTotal > 0 && combinedAfterBlock >= player.current_hp)
        {
            risks.Add(new CombatLethalRiskPayload
            {
                risk_id = "combined_damage",
                source = "enemy_intents_and_player_powers",
                will_kill_player = true,
                reason = "Combined enemy intent, Constrict, Magic Bomb, and unblockable end-of-turn/next-turn power damage after current block (including Frost orb passive block) is at least current HP.",
                incoming_damage = combinedTotal,
                damage_after_block = combinedAfterBlock,
                player_hp = player.current_hp,
                player_block = effectiveBlock
            });
        }

        return risks.ToArray();
    }

    private static bool LastEnemyDiesToLightning(Creature player)
    {
        if (player.CombatState is not { } combat || combat.Players.Count != 1 ||
            combat.RunState.GameMode != GameMode.Standard || combat.RunState.Modifiers.Count != 0 ||
            player.Player?.PlayerCombatState is not { } playerState ||
            playerState.OrbQueue.Orbs is not [LightningOrb lightning] ||
            playerState.Hand.Cards.Any(card => card is Regret))
        {
            return false;
        }

        var enemies = combat.Enemies.Where(enemy => enemy.IsAlive).Take(2).ToArray();
        if (enemies is not [var enemy] || !enemy.IsPrimaryEnemy || !enemy.IsHittable || enemy.PetOwner != null)
        {
            return false;
        }

        try
        {
            if (Hook.ShouldStopCombatFromEnding(combat))
            {
                return false;
            }

            var run = combat.RunState;
            const ValueProp props = ValueProp.Unpowered;
            var passive = lightning.PassiveVal;
            var damage = Hook.ModifyDamage(run, combat, enemy, player, passive, props,
                null, null, ModifyDamageHookType.All, CardPreviewMode.Normal, out _);
            if (GameApiCompatibility.RedirectsPreBlockDamage(combat, enemy, passive, props, player))
            {
                return false;
            }

            var unblocked = GameApiCompatibility.ModifyHpLost(run, combat, enemy, Math.Max(0, damage - enemy.Block),
                props, player, null, GameApiCompatibility.BeforeOsty);
            if (Hook.ModifyUnblockedDamageTarget(combat, enemy, unblocked, props, player) != enemy)
            {
                return false;
            }

            var hpLost = GameApiCompatibility.ModifyHpLost(run, combat, enemy, unblocked,
                props, player, null, GameApiCompatibility.AfterOsty);
            return hpLost >= enemy.CurrentHp && Hook.ShouldDie(run, combat, enemy, out _);
        }
        catch (Exception)
        {
            // An unavailable preview leaves the Doom warning in place.
            return false;
        }
    }
}
