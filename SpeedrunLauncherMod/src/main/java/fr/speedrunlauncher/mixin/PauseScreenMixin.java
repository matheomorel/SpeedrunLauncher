package fr.speedrunlauncher.mixin;

import fr.speedrunlauncher.RunLaunchState;
import java.util.function.Supplier;
import net.minecraft.client.gui.components.Button;
import net.minecraft.client.gui.screens.PauseScreen;
import net.minecraft.client.gui.screens.Screen;
import net.minecraft.network.chat.Component;
import org.spongepowered.asm.mixin.Final;
import org.spongepowered.asm.mixin.Mixin;
import org.spongepowered.asm.mixin.Shadow;
import org.spongepowered.asm.mixin.injection.At;
import org.spongepowered.asm.mixin.injection.Redirect;

/**
 * Retire le bouton « World Options... » (options.worldOptions.button,
 * champ WORLD_OPTIONS) du menu pause pendant une run : il permettrait
 * de changer difficulté/mode de jeu/commandes en pleine run.
 *
 * PauseScreen.createPauseMenu() construit Avancements, Statistiques,
 * Options et World Options via le même openScreenButton(Component,
 * Supplier). On redirige ces appels et on ne remplace que celui dont
 * le libellé est WORLD_OPTIONS, par un bouton invisible/inactif de même
 * largeur : la cellule de la grille reste occupée, les autres boutons
 * ne bougent pas et ne sont pas modifiés. Hors run, rien ne change.
 */
@Mixin(PauseScreen.class)
public abstract class PauseScreenMixin {
    @Shadow
    @Final
    private static Component WORLD_OPTIONS;

    @Redirect(
            method = "createPauseMenu",
            at = @At(
                    value = "INVOKE",
                    target = "Lnet/minecraft/client/gui/screens/PauseScreen;"
                            + "openScreenButton(Lnet/minecraft/network/chat/Component;"
                            + "Ljava/util/function/Supplier;)"
                            + "Lnet/minecraft/client/gui/components/Button;"))
    private Button speedrunlauncher$hideWorldOptions(
            PauseScreen screen, Component label, Supplier<Screen> supplier) {
        if (label == WORLD_OPTIONS && RunLaunchState.isRunActive()) {
            Button placeholder = Button.builder(Component.empty(), button -> { })
                    .width(98)
                    .build();
            placeholder.visible = false;
            placeholder.active = false;
            return placeholder;
        }
        return ((PauseScreenInvoker) screen).speedrunlauncher$openScreenButton(label, supplier);
    }
}
