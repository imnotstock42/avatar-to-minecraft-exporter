# Avatar to Minecraft: Unity exporter

A Unity tool that saves your VRChat avatar as one `.vrcmc` file, so you can play as it in Minecraft.

**You also need the Minecraft mod.** This tool only makes the file. The mod shows it in the game.

## Download

**[Download the exporter (zip)](../../raw/main/Download/Avatar-to-Minecraft-exporter.zip)**

There is also a [Unity package](../../raw/main/Download/Avatar-to-Minecraft-exporter.unitypackage) with the same files, if you prefer that.

## Install

1. Unzip the download.
2. Drag the `AvatarToMinecraft` folder into the `Assets` folder of the Unity project your avatar is in.
3. Wait for Unity to finish loading.

If you are updating, delete the old `AvatarToMinecraft` folder first.

## Export your avatar

1. In Unity, open the scene with your avatar.
2. Open **Tools > Avatar to Minecraft**. It finds the avatar by itself, or you can drag one in.
3. Press **Check setup** to see whether anything needs attention.
4. Press **Export avatar**. The `.vrcmc` file goes to your desktop unless you choose another folder.
5. In Minecraft, press **B** and drop the file on the window.

## What it exports

- Meshes, bones, blend shapes and textures
- Materials, made mainly for lilToon and Poiyomi. Other common avatar shaders are matched as closely as possible.
- FX layers, menus, toggles and facial expressions
- PhysBones, colliders, contacts and constraints
- Lip sync, blinking and eye movement
- Modular Avatar and VRCFury setups, applied to a temporary copy

Your project and avatar are not changed.

## What you need

- A Unity project with a humanoid avatar. It was made and tested with a VRChat avatar project.
- The tool runs with or without the VRChat SDK, Modular Avatar, VRCFury, lilToon or Poiyomi, but install whatever your avatar uses, so that it exports completely.

## Good to know

- **A `.vrcmc` file contains your whole avatar.** Only give it to people you would give the avatar itself to.
- Only export avatars you have the right to use, and follow the terms of whoever made them.

## Something went wrong?

Open an [issue](../../issues) with a screenshot of the message, your Unity version, and the shader your avatar uses. Please do not attach the avatar itself.

---

This is a fan-made tool. It is not affiliated with or endorsed by VRChat, Unity, Mojang or Microsoft.
