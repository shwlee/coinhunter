namespace CoinHunter.CSharp.Analysis;

internal sealed class OperationLimitException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

// Host-owned candidate profile. Bounds constrain indivisible BCL operations;
// they do not promise that allocation/GC can be preempted at an exact deadline.
public static class CheckedOperations
{
    public static bool AllowObjectAllocation(long bytes,int __line,int __column)
    {
        if(!System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
            throw BudgetGuard.Limit("call-depth",__line,__column);
        BudgetGuard.BeforeAllocation(bytes,__line,__column);
        return true;
    }
    public const int MaxCollectionCount = 65536;
    public const int MaxArrayElements = 1048576;
    public const int MaxStringCharacters = 65536;
    public static string StringConcat<TLeft,TRight>(TLeft left,TRight right,int __line,int __column)
    {
        BudgetGuard.BeforeAllocation(2048,__line,__column); // Formatting/boxing is after the guard.
        string Text<T>(T value)=>value is IFormattable f?f.ToString(null,System.Globalization.CultureInfo.InvariantCulture):value?.ToString()??"";
        var a=Text(left);var b=Text(right);
        if((long)a.Length+b.Length>MaxStringCharacters)throw BudgetGuard.Limit("string-characters",__line,__column);
        BudgetGuard.BeforeAllocation(64L+((long)a.Length+b.Length)*2,__line,__column);
        var result=string.Concat(a,b);Poll(__line,__column);return result;
    }
    public static void DebugPrint<T>(T value,int __line,int __column)
    {
        BudgetGuard.BeforeAllocation(8192,__line,__column);BudgetGuard.Print(value);Poll(__line,__column);
    }
    private static void ArrayAllocation(long length,int elementBytes,int line,int column)
    {
        if(elementBytes < 1)throw new ArgumentOutOfRangeException(nameof(elementBytes));
        if(length>=0)BudgetGuard.BeforeAllocation(256+length*elementBytes,line,column);
    }
    public static bool AllowArrayAllocation(int length,int elementBytes,int __line,int __column)
    {
        Poll(__line,__column);if(length>MaxArrayElements)throw BudgetGuard.Limit("array-elements",__line,__column);
        ArrayAllocation(length,elementBytes,__line,__column);return true;
    }
    private static void Poll(int line,int column)=>BudgetGuard.Poll(line,column);
    private static int Capacity(int value,int line,int column)
    {
        Poll(line,column);
        if(value>MaxCollectionCount)throw BudgetGuard.Limit("collection-capacity",line,column);
        if(value>=0)BudgetGuard.BeforeAllocation(4096L+value*128L,line,column);
        return value;
    }
    private static void Grow(int count,int line,int column)
    {
        Poll(line,column);
        if(count>=MaxCollectionCount)throw BudgetGuard.Limit("collection-count",line,column);
    }
    public static int ArrayLength(int length,int __line,int __column,int __elementBytes=8)
    {
        Poll(__line,__column);
        if(length>MaxArrayElements)throw BudgetGuard.Limit("array-elements",__line,__column);
        ArrayAllocation(length,__elementBytes,__line,__column);
        return length;
    }
    public static long ArrayLength(long length,int __line,int __column,int __elementBytes=8)
    {Poll(__line,__column);if(length>MaxArrayElements)throw BudgetGuard.Limit("array-elements",__line,__column);ArrayAllocation(length,__elementBytes,__line,__column);return length;}
    public static uint ArrayLength(uint length,int __line,int __column,int __elementBytes=8)
    {Poll(__line,__column);if(length>MaxArrayElements)throw BudgetGuard.Limit("array-elements",__line,__column);ArrayAllocation(length,__elementBytes,__line,__column);return length;}
    public static ulong ArrayLength(ulong length,int __line,int __column,int __elementBytes=8)
    {Poll(__line,__column);if(length>MaxArrayElements)throw BudgetGuard.Limit("array-elements",__line,__column);ArrayAllocation((long)length,__elementBytes,__line,__column);return length;}
    private static int ValueBytes<T>() => System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
    // BCL calls can allocate internally. Check actual thread allocations after
    // they return as well as at user-code checkpoints; the OS/watchdog remains
    // the fallback for indivisible framework work.
    public static T Observe<T>(T value,int __line,int __column)
    {
        Poll(__line,__column);
        if(value is System.Array array && array.Length>MaxArrayElements)throw BudgetGuard.Limit("array-elements",__line,__column);
        if(value is string text && text.Length>MaxStringCharacters)throw BudgetGuard.Limit("string-characters",__line,__column);
        if(value is not System.Array && value is System.Collections.ICollection collection && collection.Count>MaxCollectionCount)
            throw BudgetGuard.Limit("collection-count",__line,__column);
        // Some framework containers (HashSet/SortedSet/PriorityQueue) expose
        // Count without implementing the non-generic ICollection interface.
        // Never invoke a user-defined Count getter through this host bridge.
        if(value is not null && value is not System.Array && value is not System.Collections.ICollection &&
            ValueShapes.CollectionNamespace(value.GetType().Namespace ?? "") &&
            value.GetType().GetProperty("Count") is {PropertyType:var countType} property && countType==typeof(int) &&
            property.GetValue(value) is int count && count>MaxCollectionCount)
            throw BudgetGuard.Limit("collection-count",__line,__column);
        return value;
    }
    public static void Call<T>(T collection,Action<T> action,int __line,int __column)
    {Poll(__line,__column);action(collection);Observe(collection,__line,__column);}
    public static void Call(Action action,int __line,int __column)
    {Poll(__line,__column);action();Poll(__line,__column);}
    public static TResult CallResult<T,TResult>(T collection,Func<T,TResult> action,int __line,int __column)
    {Poll(__line,__column);var result=action(collection);Observe(collection,__line,__column);return Observe(result,__line,__column);}
    public static int RequestedCapacity(int value,int __line,int __column)
    {Poll(__line,__column);if(value>MaxCollectionCount)throw BudgetGuard.Limit("collection-capacity",__line,__column);return value;}
    public static TValue DictionarySet<TKey,TValue>(Dictionary<TKey,TValue> collection,TKey key,TValue value,int __line,int __column) where TKey:notnull
    {Poll(__line,__column);if(!collection.ContainsKey(key))Grow(collection.Count,__line,__column);collection[key]=value;Poll(__line,__column);return value;}
    public static TValue SetItem<TCollection,TKey,TValue>(TCollection collection,TKey key,TValue value,Action<TCollection,TKey,TValue> assign,int __line,int __column)
    {Poll(__line,__column);assign(collection,key,value);Observe(collection,__line,__column);return Observe(value,__line,__column);}
    public static Dictionary<TKey,TValue> CreateDictionary<TKey,TValue>(int __line,int __column) where TKey:notnull=>CreateDictionary<TKey,TValue>(0,__line,__column);
    public static Dictionary<TKey,TValue> CreateDictionary<TKey,TValue>(int capacity,int __line,int __column) where TKey:notnull=>new(Capacity<KeyValuePair<TKey,TValue>>(capacity,__line,__column));
    public static PriorityQueue<T,TPriority> CreatePriorityQueue<T,TPriority>(int __line,int __column)=>CreatePriorityQueue<T,TPriority>(0,__line,__column);
    public static PriorityQueue<T,TPriority> CreatePriorityQueue<T,TPriority>(int initialCapacity,int __line,int __column)=>new(Capacity<T>(initialCapacity,__line,__column));
    public static HashSet<T> CreateHashSet<T>(int __line,int __column)=>CreateHashSet<T>(0,__line,__column);
    public static HashSet<T> CreateHashSet<T>(int capacity,int __line,int __column)=>new(Capacity<T>(capacity,__line,__column));
    public static void DictionaryAdd<TKey,TValue>(Dictionary<TKey,TValue> __collection,TKey key,TValue value,int __line,int __column) where TKey:notnull
    {Grow(__collection.Count,__line,__column);if(__collection.Count==__collection.EnsureCapacity(0))GrowthAllocation<KeyValuePair<TKey,TValue>>(__collection.Count,__line,__column);__collection.Add(key,value);Poll(__line,__column);}
    public static void PriorityQueueEnqueue<T,TPriority>(PriorityQueue<T,TPriority> __collection,T element,TPriority priority,int __line,int __column)
    {Grow(__collection.Count,__line,__column);if(__collection.Count==__collection.EnsureCapacity(0))GrowthAllocation<T>(__collection.Count,__line,__column);__collection.Enqueue(element,priority);Poll(__line,__column);}
    public static bool HashSetAdd<T>(HashSet<T> __collection,T item,int __line,int __column)
    {Poll(__line,__column);if(!__collection.Contains(item)){Grow(__collection.Count,__line,__column);if(__collection.Count==__collection.EnsureCapacity(0))GrowthAllocation<T>(__collection.Count,__line,__column);}var result=__collection.Add(item);Poll(__line,__column);return result;}
    public static int ListIndexOf<T>(List<T> __collection,T item,int __line,int __column)=>ListIndexOf(__collection,item,0,__collection.Count,__line,__column);
    public static int ListIndexOf<T>(List<T> __collection,T item,int index,int __line,int __column)=>ListIndexOf(__collection,item,index,__collection.Count-index,__line,__column);
    public static int ListIndexOf<T>(List<T> __collection,T item,int index,int count,int __line,int __column)
    {
        Poll(__line,__column);
        if(index<0||index>__collection.Count)throw new ArgumentOutOfRangeException(nameof(index));
        if(count<0||count>__collection.Count-index)throw new ArgumentOutOfRangeException(nameof(count));
        var comparer=EqualityComparer<T>.Default;
        for(int i=index;i<index+count;i++){if((i&255)==0)Poll(__line,__column);if(comparer.Equals(__collection[i],item))return i;}
        Poll(__line,__column);return -1;
    }
    public static bool ListContains<T>(List<T> __collection,T item,int __line,int __column)=>ListIndexOf(__collection,item,__line,__column)>=0;
    public static bool ListRemove<T>(List<T> __collection,T item,int __line,int __column)
    {int index=ListIndexOf(__collection,item,__line,__column);if(index<0)return false;ListRemoveAt(__collection,index,__line,__column);return true;}
    public static bool QueueContains<T>(Queue<T> __collection,T item,int __line,int __column)
    {Poll(__line,__column);int i=0;var comparer=EqualityComparer<T>.Default;foreach(var value in __collection){if((i++&255)==0)Poll(__line,__column);if(comparer.Equals(value,item))return true;}Poll(__line,__column);return false;}
    public static bool AllowArrayAllocation<T>(int length,int __line,int __column)=>AllowArrayAllocation(length,ValueBytes<T>(),__line,__column);
    public static int ArrayLength<T>(int length,int __line,int __column)=>ArrayLength(length,__line,__column,ValueBytes<T>());
    public static long ArrayLength<T>(long length,int __line,int __column)=>ArrayLength(length,__line,__column,ValueBytes<T>());
    public static uint ArrayLength<T>(uint length,int __line,int __column)=>ArrayLength(length,__line,__column,ValueBytes<T>());
    public static ulong ArrayLength<T>(ulong length,int __line,int __column)=>ArrayLength(length,__line,__column,ValueBytes<T>());
    private static void Dimensions<T>(long a,long b,long c,long d,int rank,int line,int column)
    {
        Poll(line,column);
        ReadOnlySpan<long> dimensions=stackalloc long[]{a,b,c,d};
        bool empty=false;
        for(int i=0;i<rank;i++)
        {
            var dimension=dimensions[i];
            if(dimension<0)throw new ArgumentOutOfRangeException(nameof(dimension));
            if(dimension>MaxArrayElements)throw BudgetGuard.Limit("array-elements",line,column);
            empty|=dimension==0;
        }
        // CLR shape construction can overflow even when a later dimension is
        // zero. Bound the nonzero dimension product before entering the CLR.
        long total=1;
        for(int i=0;i<rank;i++)
        {if(dimensions[i]==0)continue;if(total>MaxArrayElements/dimensions[i])throw BudgetGuard.Limit("array-elements",line,column);total*=dimensions[i];}
        ArrayAllocation(empty?0:total,ValueBytes<T>(),line,column);
    }
    public static T[,] CreateArray2<T>(long a,long b,int __line,int __column)
    {Dimensions<T>(a,b,1,1,2,__line,__column);var result=new T[(int)a,(int)b];Poll(__line,__column);return result;}
    public static T[,,] CreateArray3<T>(long a,long b,long c,int __line,int __column)
    {Dimensions<T>(a,b,c,1,3,__line,__column);var result=new T[(int)a,(int)b,(int)c];Poll(__line,__column);return result;}
    public static T[,,,] CreateArray4<T>(long a,long b,long c,long d,int __line,int __column)
    {Dimensions<T>(a,b,c,d,4,__line,__column);var result=new T[(int)a,(int)b,(int)c,(int)d];Poll(__line,__column);return result;}
    private static int Capacity<T>(int capacity,int line,int column)
    {
        Poll(line,column);
        if(capacity>MaxCollectionCount)throw BudgetGuard.Limit("collection-capacity",line,column);
        if(capacity>=0)BudgetGuard.BeforeAllocation(4096L+capacity*(128L+2L*ValueBytes<T>()),line,column);
        return capacity;
    }
    private static void GrowthAllocation<T>(int count,int line,int column)=>BudgetGuard.BeforeAllocation(4096L+Math.Max(4L,count*2L)*(128L+2L*ValueBytes<T>()),line,column);
    public static List<T> CreateList<T>(int __line,int __column)=>CreateList<T>(0,__line,__column);
    public static List<T> CreateList<T>(int capacity,int __line,int __column)=>new(Capacity<T>(capacity,__line,__column));
    public static Queue<T> CreateQueue<T>(int __line,int __column)=>CreateQueue<T>(0,__line,__column);
    public static Queue<T> CreateQueue<T>(int capacity,int __line,int __column)=>new(Capacity<T>(capacity,__line,__column));
    public static Dictionary<int,T> CreateDictionary<T>(int __line,int __column)=>CreateDictionary<T>(0,__line,__column);
    public static Dictionary<int,T> CreateDictionary<T>(int capacity,int __line,int __column)=>new(Capacity<T>(capacity,__line,__column));
    public static PriorityQueue<T,int> CreatePriorityQueue<T>(int __line,int __column)=>CreatePriorityQueue<T>(0,__line,__column);
    public static PriorityQueue<T,int> CreatePriorityQueue<T>(int capacity,int __line,int __column)=>new(Capacity<T>(capacity,__line,__column));
    public static void ListAdd<T>(List<T> __collection,T item,int __line,int __column)
    {Grow(__collection.Count,__line,__column);if(__collection.Count==__collection.Capacity)GrowthAllocation<T>(__collection.Count,__line,__column);__collection.Add(item);Poll(__line,__column);}
    public static void QueueEnqueue<T>(Queue<T> __collection,T item,int __line,int __column)
    {Grow(__collection.Count,__line,__column);if(__collection.Count==__collection.EnsureCapacity(0))GrowthAllocation<T>(__collection.Count,__line,__column);__collection.Enqueue(item);Poll(__line,__column);}
    public static void DictionaryAdd<T>(Dictionary<int,T> __collection,int key,T value,int __line,int __column)
    {Grow(__collection.Count,__line,__column);if(__collection.Count==__collection.EnsureCapacity(0))GrowthAllocation<T>(__collection.Count,__line,__column);__collection.Add(key,value);Poll(__line,__column);}
    public static void PriorityQueueEnqueue<T>(PriorityQueue<T,int> __collection,T element,int priority,int __line,int __column)
    {Grow(__collection.Count,__line,__column);if(__collection.Count==__collection.EnsureCapacity(0))GrowthAllocation<T>(__collection.Count,__line,__column);__collection.Enqueue(element,priority);Poll(__line,__column);}
    public static void ListRemoveAt<T>(List<T> __collection,int index,int __line,int __column)
    {Poll(__line,__column);__collection.RemoveAt(index);Poll(__line,__column);}
    public static List<int> CreateList(int __line,int __column)=>CreateList(0,__line,__column);
    public static List<int> CreateList(int capacity,int __line,int __column)=>new(Capacity(capacity,__line,__column));
    public static Queue<int> CreateQueue(int __line,int __column)=>CreateQueue(0,__line,__column);
    public static Queue<int> CreateQueue(int capacity,int __line,int __column)=>new(Capacity(capacity,__line,__column));
    public static HashSet<int> CreateHashSet(int __line,int __column)=>CreateHashSet(0,__line,__column);
    public static HashSet<int> CreateHashSet(int capacity,int __line,int __column)=>new(Capacity(capacity,__line,__column));
    public static Dictionary<int,int> CreateDictionary(int __line,int __column)=>CreateDictionary(0,__line,__column);
    public static Dictionary<int,int> CreateDictionary(int capacity,int __line,int __column)=>new(Capacity(capacity,__line,__column));
    public static PriorityQueue<int,int> CreatePriorityQueue(int __line,int __column)=>CreatePriorityQueue(0,__line,__column);
    public static PriorityQueue<int,int> CreatePriorityQueue(int initialCapacity,int __line,int __column)=>new(Capacity(initialCapacity,__line,__column));
    public static void ListAdd(List<int> __collection,int item,int __line,int __column)
    {Grow(__collection.Count,__line,__column);if(__collection.Count==__collection.Capacity)GrowthAllocation(__collection.Count,__line,__column);__collection.Add(item);Poll(__line,__column);}
    public static void QueueEnqueue(Queue<int> __collection,int item,int __line,int __column)
    {Grow(__collection.Count,__line,__column);if(__collection.Count==__collection.EnsureCapacity(0))GrowthAllocation(__collection.Count,__line,__column);__collection.Enqueue(item);Poll(__line,__column);}
    public static void PriorityQueueEnqueue(PriorityQueue<int,int> __collection,int element,int priority,int __line,int __column)
    {Grow(__collection.Count,__line,__column);if(__collection.Count==__collection.EnsureCapacity(0))GrowthAllocation(__collection.Count,__line,__column);__collection.Enqueue(element,priority);Poll(__line,__column);}
    private static void GrowthAllocation(int count,int line,int column)=>BudgetGuard.BeforeAllocation(4096L+Math.Max(4L,count*2L)*128L,line,column);
    public static bool HashSetAdd(HashSet<int> __collection,int item,int __line,int __column)
    {
        Poll(__line,__column);
        if(__collection.Count>=MaxCollectionCount&&!__collection.Contains(item))throw BudgetGuard.Limit("collection-count",__line,__column);
        if(__collection.Count==__collection.EnsureCapacity(0)&&!__collection.Contains(item))GrowthAllocation(__collection.Count,__line,__column);
        var result=__collection.Add(item);Poll(__line,__column);return result;
    }
    public static void DictionaryAdd(Dictionary<int,int> __collection,int key,int value,int __line,int __column)
    {
        Poll(__line,__column);
        if(__collection.Count>=MaxCollectionCount&&!__collection.ContainsKey(key))throw BudgetGuard.Limit("collection-count",__line,__column);
        if(__collection.Count==__collection.EnsureCapacity(0)&&!__collection.ContainsKey(key))GrowthAllocation(__collection.Count,__line,__column);
        __collection.Add(key,value);Poll(__line,__column);
    }
    public static int ListIndexOf(List<int> __collection,int item,int __line,int __column)=>ListIndexOf(__collection,item,0,__collection.Count,__line,__column);
    public static int ListIndexOf(List<int> __collection,int item,int index,int __line,int __column)=>ListIndexOf(__collection,item,index,__collection.Count-index,__line,__column);
    public static int ListIndexOf(List<int> __collection,int item,int index,int count,int __line,int __column)
    {
        // Validate before traversing; no partial mutation occurs on interruption.
        Poll(__line,__column);
        if(index<0||index>__collection.Count)throw new ArgumentOutOfRangeException(nameof(index));
        if(count<0||count>__collection.Count-index)throw new ArgumentOutOfRangeException(nameof(count));
        for(int i=index;i<index+count;i++){if((i&255)==0)Poll(__line,__column);if(__collection[i]==item)return i;}
        Poll(__line,__column);return -1;
    }
    public static bool ListContains(List<int> __collection,int item,int __line,int __column)=>ListIndexOf(__collection,item,__line,__column)>=0;
    public static bool QueueContains(Queue<int> __collection,int item,int __line,int __column)
    {
        Poll(__line,__column);int i=0;
        foreach(var value in __collection){if((i++&255)==0)Poll(__line,__column);if(value==item)return true;}
        Poll(__line,__column);return false;
    }
    public static bool ListRemove(List<int> __collection,int item,int __line,int __column)
    {
        int index=ListIndexOf(__collection,item,__line,__column);if(index<0)return false;
        ListRemoveAt(__collection,index,__line,__column);return true;
    }
    public static void ListRemoveAt(List<int> __collection,int index,int __line,int __column)
    {Poll(__line,__column);__collection.RemoveAt(index);Poll(__line,__column);}
}
