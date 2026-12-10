<p align="center">
  <img src="macOS/Resources/AppIcon-README.png" width="128" height="128" alt="FreeFlow icon">
</p>

<h1 align="center">FreeFlow</h1>

<p align="center">
  Free and open source alternative to <a href="https://wisprflow.ai">Wispr Flow</a>, <a href="https://superwhisper.com">Superwhisper</a>, and <a href="https://monologue.to">Monologue</a>.
</p>

<p align="center">
  <a href="https://github.com/zachlatta/freeflow/releases/latest/download/FreeFlow.dmg"><b>⬇ Download FreeFlow.dmg</b></a><br>
  <sub>Works on all Macs (Apple Silicon + Intel)</sub>
</p>

---

<p align="center">
  <img src="macOS/Resources/demo.gif" alt="FreeFlow demo" width="600">
</p>

I like the concept of apps like [Wispr Flow](https://wisprflow.ai/), [Superwhisper](https://superwhisper.com/), and [Monologue](https://www.monologue.to/) that use AI to add accurate and easy-to-use transcription to your computer, but they all charge fees of ~$10/month when the underlying AI models are free to use or cost pennies.

So over the weekend I vibe-coded my own free version!

It's called FreeFlow. Here's how it works:

1. Download the app from above or [click here](https://github.com/zachlatta/freeflow/releases/latest/download/FreeFlow.dmg)
2. Get a free Groq API key from [groq.com](https://groq.com/)
3. Press and hold `Fn` anytime to start recording and have whatever you say pasted into the current text field

One of the cool features is that it's context aware. If you're replying to an email, it'll read the names of the people you're replying to and make sure to spell their names correctly. Same with if you're dictating into a terminal or another app. This is the same thing as Monologue's "Deep Context" feature.

An added bonus is that there's no FreeFlow server, so no data is stored or retained - making it more privacy friendly than the SaaS apps. The only information that leaves your computer are the API calls to Groq's transcription and LLM API (LLM is for post-processing the transcription to adapt to context).

### Windows

A Windows port (C# / .NET 8 / WPF) lives in the `Windows/` folder. It is distributed as a CI-built zip artifact rather than a signed installer, and requires the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0).

1. Download/extract the Windows build (or build from source: `dotnet build Windows/FreeFlow/FreeFlow.csproj`)
2. Run `FreeFlow.exe` — it sits in the system tray; on first run Settings opens automatically
3. Paste a free Groq API key from [groq.com](https://groq.com/) into Settings and save
4. Hold `Win + J` (configurable in Settings) to record, release to have the transcript pasted into the current text field

With post-processing enabled (default), FreeFlow sends the audio plus a screenshot of the active window to Groq so names/terms from your screen are spelled correctly. Errors are logged to `%APPDATA%\FreeFlow\freeflow.log` (tray icon → View Logs).

### FAQ

**Why does this use Groq instead of a local transcription model?**

I love this idea, and originally planned to build FreeFlow using local models, but to have post-processing (that's where you get correctly spelled names when replying to emails / etc), you need to have a local LLM too.

If you do that, the total pipeline takes too long for the UX to be good (5-10 seconds per transcription instead of <1s). I also had concerns around battery life.

Some day!

## License

Licensed under the MIT license.
