package fr.speedrunlauncher.mixin;

import fr.speedrunlauncher.RunLaunchState;
import net.minecraft.client.Minecraft;
import net.minecraft.client.gui.components.Button;
import net.minecraft.client.gui.screens.TitleScreen;
import net.minecraft.client.gui.screens.worldselection.CreateWorldScreen;
import net.minecraft.network.chat.Component;
import org.spongepowered.asm.mixin.Mixin;
import org.spongepowered.asm.mixin.injection.At;
import org.spongepowered.asm.mixin.injection.Inject;
import org.spongepowered.asm.mixin.injection.callback.CallbackInfo;
import org.spongepowered.asm.mixin.injection.callback.CallbackInfoReturnable;

@Mixin(TitleScreen.class)
public abstract class TitleScreenMixin {
    /** Retour au menu titre = fin de run : timer HUD arrêté et réinitialisé. */
    @Inject(method = "init", at = @At("HEAD"))
    private void speedrunlauncher$clearRun(CallbackInfo ci) {
        RunLaunchState.clearRun();
    }

    @Inject(method = "createNormalMenuOptions", at = @At("HEAD"), cancellable = true)
    private void speedrunlauncher$replaceMenu(int y, int spacing, CallbackInfoReturnable<Integer> cir) {
        Button launchRun = Button.builder(Component.literal("Lancer la run"), button -> {
            if (RunLaunchState.requestRun()) {
                CreateWorldScreen.openFresh(Minecraft.getInstance(), () -> { });
            }
        }).bounds(((TitleScreen) (Object) this).width / 2 - 100, y, 200, 20).build();

        ((ScreenInvoker) (Object) this).speedrunlauncher$addRenderableWidget(launchRun);
        cir.setReturnValue(y + spacing * 3);
    }
}
