using System.Collections.Generic;

// Data-only struct, tuple position, rectangular visits and jagged offsets.
public class Player
{
    public struct Step
    {
        public int Position;
        public int FirstDirection;
    }

    private int columns;
    private int rows;
    private bool[,] visited;
    private Queue<Step> queue;
    private int[][] offsets;

    public void Initialize(int myNumber, int column, int row)
    {
        columns = column;
        rows = row;
        visited = new bool[row, column];
        queue = new Queue<Step>(column * row);
        offsets = new int[][] {
            new int[] { -1, 0 }, new int[] { 0, -1 },
            new int[] { 1, 0 }, new int[] { 0, 1 }
        };
    }

    public string GetName()
    {
        return "Structured BFS";
    }

    public int MoveNext(int[] map, int myPosition, int[] items)
    {
        for (int y = 0; y < rows; y++)
            for (int x = 0; x < columns; x++)
                visited[y, x] = false;

        queue.Clear();
        (int X, int Y) start = (myPosition % columns, myPosition / columns);
        visited[start.Y, start.X] = true;
        queue.Enqueue(new Step { Position = myPosition, FirstDirection = -1 });
        while (queue.Count > 0)
        {
            Step current = queue.Dequeue();
            if (current.Position != myPosition && map[current.Position] > 0)
                return current.FirstDirection;
            int x = current.Position % columns;
            int y = current.Position / columns;
            for (int direction = 0; direction < 4; direction++)
            {
                int nx = x + offsets[direction][0];
                int ny = y + offsets[direction][1];
                if (nx < 0 || nx >= columns || ny < 0 || ny >= rows || visited[ny, nx]) continue;
                int next = ny * columns + nx;
                if (map[next] == -1) continue;
                visited[ny, nx] = true;
                queue.Enqueue(new Step {
                    Position = next,
                    FirstDirection = current.FirstDirection == -1 ? direction : current.FirstDirection
                });
            }
        }
        return -1;
    }
}
