using System;

namespace FileSystem.Util
{
    /// <summary>
    /// Growable array (own replacement of List&lt;T&gt;). Also usable as a stack
    /// through <see cref="Push"/> / <see cref="Pop"/> / <see cref="Peek"/>.
    /// </summary>
    internal sealed class DynamicArray<T>
    {
        private T[] items;
        private int count;

        public DynamicArray(int capacity = 4)
        {
            items = new T[capacity < 1 ? 1 : capacity];
        }

        public int Count => count;

        public T this[int index]
        {
            get
            {
                CheckIndex(index);
                return items[index];
            }
            set
            {
                CheckIndex(index);
                items[index] = value;
            }
        }

        public void Add(T item)
        {
            if (count == items.Length)
            {
                T[] bigger = new T[items.Length * 2];
                for (int i = 0; i < count; i++)
                {
                    bigger[i] = items[i];
                }
                items = bigger;
            }
            items[count++] = item;
        }

        public void Push(T item) => Add(item);

        public T Pop()
        {
            if (count == 0)
            {
                throw new InvalidOperationException("The stack is empty.");
            }
            T item = items[--count];
            items[count] = default(T);
            return item;
        }

        public T Peek()
        {
            if (count == 0)
            {
                throw new InvalidOperationException("The stack is empty.");
            }
            return items[count - 1];
        }

        public void Clear()
        {
            for (int i = 0; i < count; i++)
            {
                items[i] = default(T);
            }
            count = 0;
        }

        private void CheckIndex(int index)
        {
            if (index < 0 || index >= count)
            {
                throw new IndexOutOfRangeException();
            }
        }
    }
}
