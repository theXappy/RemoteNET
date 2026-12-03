global using NUnit.Framework;

// Each target is injected in its own turn: the fixtures must never run side by side.
[assembly: NonParallelizable]
[assembly: LevelOfParallelism(1)]
