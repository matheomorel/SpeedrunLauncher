package fr.speedrunlauncher.mixin;

import java.util.function.Supplier;
import net.minecraft.client.gui.components.Button;
import net.minecraft.client.gui.screens.PauseScreen;
import net.minecraft.client.gui.screens.Screen;
import net.minecraft.network.chat.Component;
import org.spongepowered.asm.mixin.Mixin;
import org.spongepowered.asm.mixin.gen.Invoker;

@Mixin(PauseScreen.class)
public interface PauseScreenInvoker {
    @Invoker("openScreenButton")
    Button speedrunlauncher$openScreenButton(Component label, Supplier<Screen> supplier);
}
