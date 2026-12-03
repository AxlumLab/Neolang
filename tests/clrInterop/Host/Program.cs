var mover = Scripts.Module.CreateMover();
int first = mover.Tick();
int second = mover.Tick();
System.Console.WriteLine($"Tick returned {first}, {second}");
return first == 1 && second == 2 && !mover.GetType().IsVisible ? 0 : 1;
