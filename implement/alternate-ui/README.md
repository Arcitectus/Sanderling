# Alternate UI for EVE Online

![Alternate UI for EVE Online, this part shows the Overview.](./../../guide/image/2020-01-30.eve-online-overview-alternate-ui-and-game-client.png)

The alternate UI is a web-based user interface for the EVE Online client. Because of the HTML based rendering, this user interface is better accessible with screen-readers.

The alternate UI also lets you play the game from other devices that cannot run the EVE Online client but have a web browser. This way, you can play the game from your android smartphone or iPhone. This remote-play is possible because of the division into a frontend and backend, which communicate only via HTTP. The backend runs on the same machine as the EVE Online client and runs an HTTP server. The web-based frontend then connects to this HTTP server to read the game client's contents and send input commands.

This tool also shows the UI tree from the game client and presents the properties of the UI nodes in text form.

![Alternate UI for EVE Online, Visualization of the UI tree](./../../guide/image/2020-07-12-visualize-ui-tree.png)

There can be more than a thousand nodes in the UI tree, even in simple scenarios. And each of the nodes, in turn, can have many properties. So we have tens of thousands of properties in the UI tree when more objects are on the screen.

This quantity might make for a confusing impression, so I introduced a way to better focus on what interests us in a given moment: In the alternate UI, we can expand and collapse individual nodes of the UI tree. For a collapsed node, it only shows a small summary, not all properties. When we get the first memory reading, all nodes are displayed collapsed, so only the summary of the root node is shown. We can expand that and then the children of the root node. This way, we can descend into the parts of the tree we want to see.

![Screenshot showing both the game client and the tree view in the alternate UI, illustrating the relations between the different representations of the same UI elements.](./../../guide/image/2020-03-11-eve-online-parsed-user-interface-inventory-inspect.png)

There are two ways to get a memory reading into this interface:

+ Load from a live EVE Online client process. This user interface offers input elements to interact with input elements in the EVE Online client. Note: When we send an input command to the EVE Online client this way, the tool will switch the input focus to the EVE Online window and bring it to the foreground. If you run this user interface on the same desktop as the EVE Online client, place them side-by-side to avoid interference between the web browser window and the game client window so they don't overlap.

+ Load from a file: You can load memory readings in the JSON format you have saved earlier. Since this memory reading does not correspond to a live process, we only use this option to explore the general structure of information in the game client's memory.

## Guide on the Parsing Library and Examples

Besides the program to read the UI tree from the game client, there is also a parsing library to help make sense of the raw UI tree.

For a guide on the structures in the parsed memory reading, see <https://to.botlab.org/guide/parsed-user-interface-of-the-eve-online-game-client>

Developers use the parsing library to make ratting, mining, and mission running bots and intel tools. Following are some links to bots and tools using the parsing library:

+ <https://forum.botlab.org/t/list-of-eve-online-bots-for-beginners/629>
+ <https://catalog.botlab.org/?q=eve%2Bonline>

## Setup

Using the Pine runtime, we can run the alternative UI directly from the source code, loading directly from GitHub or a copy on the local file system.

Download `pine-bin-v0.6.1-win-x64.zip` from the [Pine 0.6.1 release](https://github.com/pine-vm/pine/releases/tag/v0.6.1) and extract it. It contains `pine.exe` and does not require a separate .NET runtime installation.

## Usage

In PowerShell, run the following command from `implement/alternate-ui`, replacing the path to `pine.exe` with the path where you extracted it:

```powershell
& "C:\path\to\pine.exe" run-server --public-urls="http://*:80" --deploy=./source/
```

To load the app from GitHub instead, pass the URL of the [`implement/alternate-ui/source` directory](https://github.com/Arcitectus/Sanderling/tree/2195ec5a32235970c041538f2c11f2bdb5bbf152/implement/alternate-ui/source) to `--deploy`.

The command starts a web server on port 80. If the port is already in use, the command fails with a message like this:

> System.IO.IOException: Failed to bind to address http://[::]:80: address already in use.

After starting the web server, you don't need to look at the shell window anymore, but leave it in the background. Closing the shell window would also stop the web server process.

Use a web browser (tested with Chrome and Firefox) to navigate to http://localhost:80/
There you find the Alternate EVE Online UI.

At the top, you find a section titled 'Select a source for the memory reading'. Here are two radio buttons to choose between the two possible sources:

+ From file
+ From live game client process

### Reading from file

Here you can load memory readings from JSON files.
After loading a memory reading, you can inspect it:

> Successfully read the reading from the file. Below is an interactive tree view to explore this reading. You can expand and collapse individual nodes.

### Reading from live process

When reading from a live process, the system needs to perform a setup steps, including the search for the root of the UI tree in the EVE Online client process. During the setup stage you will see diverse messages informing about the current step.

The memory reading setup should complete within 20 seconds. 

If no EVE Online client is started, it displays following message:

> Looks like there is no EVE Online client process started. I continue looking in case one is started...

As long as reading from live process is selected, the program tries once per seconds to get a new memory reading from the game client.

When setup is complete you see following message:

> Successfully read from the memory of the live process

Below is a button labeled:

> Click here to download this reading to a JSON file.

The memory reading file you can download here is useful for collaboration: In the 'Reading from file' section, people can load this file into the UI to see the same memory reading that you had on your system. 

Under the save button, you get tools for closer examination of the memory reading:

> Below is an interactive tree view to explore this reading. You can expand and collapse individual nodes.

### Enabling the Elm Inspection ('Debugger') Tool

To use the Elm inspection tool in the frontend, open the page http://localhost:80/with-inspector instead of http://localhost:80

## Building the standalone frontend

From `implement/alternate-ui/source`, run:

```powershell
& "C:\path\to\pine.exe" elm make src/Frontend/Main.elm --output=./eve-online-alternate-ui.html
```
