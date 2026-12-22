using System;
using UnityEngine;

// Small stand-ins for game types referenced by ported data classes (no gameplay behaviour needed by generation).

/// <summary>Localisation phrase (token + serialized English text; no translation database).</summary>
public static class Translate
{
    [Serializable]
    public class Phrase
    {
        public string token;
        [SerializeField] private string legacyEnglish;
        public Phrase() { }
        public Phrase(string token, string english) { this.token = token; legacyEnglish = english; }
        public string english { get => legacyEnglish ?? token; set => legacyEnglish = value; }
        public bool IsValid() => !string.IsNullOrEmpty(token);
    }
}

/// <summary>Map renderer LOD reference (rendering only).</summary>
[Serializable]
public class RendererLOD { }

namespace UnityEngine
{
    public class Sprite : Object { }
}

/// <summary>Facepunch IntrusiveMinHeap (decompiled): insertion order on ties matters for PathFinder determinism.</summary>
public struct IntrusiveMinHeap<T> where T : class, IMinHeapNode<T>
{
    private T head;

    public bool Empty => head == null;

    public void Add(T item)
    {
        if (head == null)
        {
            head = item;
            return;
        }
        if (head.child == null && item.order <= head.order)
        {
            T child = head;
            item.child = child;
            head = item;
            return;
        }
        T child2 = head;
        while (child2.child != null && child2.child.order < item.order)
        {
            child2 = child2.child;
        }
        T child3 = child2.child;
        item.child = child3;
        child2.child = item;
    }

    public T Pop()
    {
        T result = head;
        head = head.child;
        result.child = null;
        return result;
    }
}

public interface IMinHeapNode<T>
{
    T child { get; set; }
    int order { get; }
}

public interface ILinkedListNode<T>
{
    T next { get; set; }
}
