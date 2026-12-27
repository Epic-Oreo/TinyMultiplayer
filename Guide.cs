using TinyLib.UI;
using TinyMultiplayer.Net;

namespace TinyMultiplayer
{
  /// <summary>TinyMultiplayer's pages in TinyLib's Guide Book.</summary>
  internal static class Guide
  {
    private const string Mod = "TinyMultiplayer";

    public static void Register()
    {
      TinyUI.AddGuidePage(Mod, "Hosting your farm",
        "Up to three friends can join your farm. You all share the same land, gold and storage.\n\n" +
        "1. Load your farm.\n" +
        "2. Open the TinyT menu and find Multiplayer.\n" +
        "3. Set your name, and a password if you want one.\n" +
        "4. Press Host.\n" +
        "5. Send your friends the address shown in the menu.\n\n" +
        "That address works for friends on your own network. To play over the internet, forward TCP port " + Protocol.DefaultPort +
        " on your router and send your public address, or have everyone use a VPN such as Tailscale.\n\n" +
        "Host on Steam lets Steam friends join from their own menu, but it hasn't been tested yet.\n\n" +
        "Everyone needs the same game version and the same content mods. If something doesn't match, joining tells you what.", "Apple Pie");

      TinyUI.AddGuidePage(Mod, "Joining a friend",
        "1. Stay on the title screen; don't load a farm.\n" +
        "2. Open the TinyT menu and find Multiplayer.\n" +
        "3. Set your name, and the password if the host has one.\n" +
        "4. Type the host's address and press Join.\n\n" +
        "You play on a copy of the host's farm. It's never saved on your computer, and your own farms aren't touched.\n\n" +
        "To leave, press Leave or quit to the main menu. If the connection drops, the game tries to rejoin for a minute.", "Cookie");

      TinyUI.AddGuidePage(Mod, "Playing together",
        "CHAT\n" +
        "Open the console (the ` key by default) and type. Lines that don't start with / go to everyone.\n\n" +
        "CURSORS\n" +
        "You can see your friends' cursors, each with their name and colour.\n\n" +
        "GOOD TO KNOW\n" +
        "- The host's game runs the farm, so what a friend does can take a moment to happen.\n" +
        "- Everyone can manage the workers (jobs, names, hats, levels, retiring) and set up auto seeders. The gold and items are shared.\n" +
        "- When the host stops, everyone goes back to the main menu.\n\n" +
        "COMMANDS\n" +
        "- /host [port] [password]\n" +
        "- /join <address> [password]\n" +
        "- /say <text>\n" +
        "- /mp: who is connected\n" +
        "- /mp stop: stop hosting, or leave\n" +
        "- /mp name <name>: change your name", "Tea");
    }
  }
}
