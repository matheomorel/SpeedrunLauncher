package fr.speedrunlauncher.mixin;

import fr.speedrunlauncher.RunLaunchState;
import fr.speedrunlauncher.RunTimer;
import net.minecraft.client.DeltaTracker;
import net.minecraft.client.Minecraft;
import net.minecraft.client.gui.Font;
import net.minecraft.client.gui.GuiGraphicsExtractor;
import net.minecraft.client.gui.Hud;
import org.spongepowered.asm.mixin.Mixin;
import org.spongepowered.asm.mixin.injection.At;
import org.spongepowered.asm.mixin.injection.Inject;
import org.spongepowered.asm.mixin.injection.callback.CallbackInfo;

/**
 * Chronomètre HUD intégré (monochrome, coin supérieur gauche).
 *
 * Le datapack du mod tiers timer-for-speedruns n'est pas chargé sans
 * Fabric API (Resource Loader absent : fabric-api-base manquant), donc
 * ses fonctions scoreboard/title ne tournent jamais. Ce timer-ci ne
 * dépend que de notre mod : armé au clic « Lancer la run », démarré à
 * la première frame HUD dans le monde (Hud.extractRenderState retourne
 * tôt pendant l'écran de chargement du niveau), arrêté au retour titre.
 */
@Mixin(Hud.class)
public abstract class HudTimerMixin {
    @Inject(method = "extractRenderState", at = @At("TAIL"))
    private void speedrunlauncher$drawRunTimer(
            GuiGraphicsExtractor graphics, DeltaTracker deltaTracker, CallbackInfo ci) {
        RunTimer timer = RunLaunchState.timer();
        if (!timer.isActive()) {
            return;
        }
        Minecraft minecraft = Minecraft.getInstance();
        if (minecraft.level == null || minecraft.player == null) {
            return;
        }
        long now = System.nanoTime();
        timer.startIfArmed(now);
        RunLaunchState.reportTimerIfDue(now);
        if (((Hud) (Object) this).isHidden()) {
            return;
        }
        String text = timer.formatted(now);
        Font font = minecraft.font;
        int x = 4;
        int y = 4;
        graphics.fill(x - 2, y - 2, x + font.width(text) + 2, y + font.lineHeight + 1, 0x66000000);
        graphics.text(font, text, x, y, 0xFFFFFFFF, true);
    }
}
