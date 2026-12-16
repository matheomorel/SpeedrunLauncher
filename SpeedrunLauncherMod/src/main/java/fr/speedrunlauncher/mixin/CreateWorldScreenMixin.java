package fr.speedrunlauncher.mixin;

import fr.speedrunlauncher.RunLaunchState;
import fr.speedrunlauncher.RunRequest;
import net.minecraft.client.gui.screens.worldselection.CreateWorldScreen;
import net.minecraft.client.gui.screens.worldselection.WorldCreationUiState;
import net.minecraft.world.Difficulty;
import org.spongepowered.asm.mixin.Mixin;
import org.spongepowered.asm.mixin.injection.At;
import org.spongepowered.asm.mixin.injection.Inject;
import org.spongepowered.asm.mixin.injection.callback.CallbackInfo;

@Mixin(CreateWorldScreen.class)
public abstract class CreateWorldScreenMixin {
    @Inject(method = "init", at = @At("HEAD"))
    private void speedrunlauncher$configureWorld(CallbackInfo ci) {
        RunRequest request = RunLaunchState.pendingRun();
        if (request == null) {
            return;
        }

        WorldCreationUiState state = ((CreateWorldScreen) (Object) this).getUiState();
        state.setName(request.worldName());
        state.setGameMode(WorldCreationUiState.SelectedGameMode.SURVIVAL);
        state.setDifficulty(Difficulty.NORMAL);
        state.setAllowCommands(false);
        state.setSeed(request.seed());
    }

    @Inject(method = "init", at = @At("TAIL"))
    private void speedrunlauncher$createWorld(CallbackInfo ci) {
        if (RunLaunchState.consumeRun() != null) {
            ((CreateWorldScreenInvoker) this).speedrunlauncher$createWorld();
        }
    }
}
