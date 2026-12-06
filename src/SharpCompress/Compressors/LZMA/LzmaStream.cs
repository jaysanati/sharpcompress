using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.Common;
using SharpCompress.Compressors.LZMA.LZ;
using SharpCompress.IO;

namespace SharpCompress.Compressors.LZMA;

public partial class LzmaStream : Stream, IStreamStack, IAsyncDisposable
{
    private readonly Stream? _inputStream;
    private readonly long _inputSize;
    private readonly long _outputSize;
    private readonly bool _leaveOpen;

    private readonly int _dictionarySize;
    private readonly OutWindow _outWindow = new();
    private readonly RangeCoder.Decoder _rangeDecoder = new();
    private Decoder? _decoder;

    private long _position;
    private bool _endReached;
    private long _availableBytes;
    private long _rangeDecoderLimit;
    private long _inputPosition;

    // LZMA2
    private readonly bool _isLzma2;
    private bool _uncompressedChunk;
    private bool _needDictReset = true;
    private bool _needProps = true;
#if !LEGACY_DOTNET
    private bool _bufferedAsyncChunkReady;
#endif

    private readonly Encoder? _encoder;
    private readonly Lzma2EncoderStream? _lzma2Encoder;
    private byte[]? _asyncHeaderBuffer;

    internal void Abort()
    {
        if (_isDisposed)
        {
            return;
        }
        _isDisposed = true;
        _lzma2Encoder?.Abort();
        ReleaseBuffers();
    }

    private bool _isDisposed;
    private ExceptionDispatchInfo? decodeFailure;
    private ReadMode _readMode;

    private enum ReadMode
    {
        None,
        Synchronous,
        Asynchronous,
    }

    private LzmaStream(
        byte[] properties,
        Stream inputStream,
        long inputSize,
        long outputSize,
        bool isLzma2,
        bool leaveOpen = false
    )
    {
        if (properties.Length != (isLzma2 ? 1 : 5))
        {
            throw new InvalidFormatException("Invalid LZMA coder property length.");
        }
        _inputStream = inputStream;
        _inputSize = inputSize;
        _outputSize = outputSize;
        _isLzma2 = isLzma2;
        _leaveOpen = leaveOpen;
        if (!isLzma2)
        {
            var declaredSize = BinaryPrimitives.ReadUInt32LittleEndian(properties.AsSpan(1));
            // Preserve the unknown-size format rejection before applying configured limits.
            if (outputSize < 0 && (declaredSize == 0 || declaredSize > int.MaxValue))
            {
                throw new InvalidFormatException("Invalid LZMA dictionary size.");
            }
            _dictionarySize = GetEffectiveDictionarySize(declaredSize, outputSize);
            DictionarySizeLimits.Validate(_dictionarySize, DictionarySizeLimits.Lzma, "LZMA");
            _decoder = new Decoder();
            _decoder.SetDecoderProperties(properties);
            Properties = properties;

            _availableBytes = outputSize < 0 ? long.MaxValue : outputSize;
            _rangeDecoderLimit = inputSize;
            // Validate decoder properties before acquiring the dictionary buffer.
            _outWindow.Create(_dictionarySize);
        }
        else
        {
            _dictionarySize = GetLzma2DictionarySize(properties[0], outputSize);

            Properties = new byte[1];
            _availableBytes = 0;
            // Keep the declared window for ring positions and match distances, but limit storage
            // as history grows. A small stream need not fill its declared window.
            _outWindow.Create(_dictionarySize, DictionarySizeLimits.Lzma2);
        }
    }

    internal static int GetEffectiveDictionarySize(long declaredSize, long outputSize)
    {
        // No match can reach beyond the complete output. Keep the calculation wide until
        // after clamping, since valid on-disk dictionaries can exceed Int32.MaxValue.
        var size = Math.Max(
            4096,
            outputSize >= 0 ? Math.Min(declaredSize, outputSize) : declaredSize
        );
        if (declaredSize < 0)
        {
            throw new InvalidParamException();
        }
        if (size > int.MaxValue)
        {
            // A valid dictionary whose effective window exceeds this decoder's Int32 window.
            throw new NotSupportedException(
                $"LZMA window of {size} bytes exceeds this decoder's maximum of {int.MaxValue} bytes."
            );
        }
        return (int)size;
    }

    internal static int GetLzma2DictionarySize(byte property, long outputSize = -1)
    {
        if (property > 40)
        {
            throw new InvalidParamException();
        }
        var declaredSize =
            property == 40 ? uint.MaxValue : (2L | (property & 1)) << ((property >> 1) + 11);
        // DictionarySizeLimits.Lzma2 bounds the retained history in OutWindow, not the
        // declared dictionary, so a small stream with a large declared window still decodes.
        return GetEffectiveDictionarySize(declaredSize, outputSize);
    }

    public static LzmaStream Create(
        byte[] properties,
        Stream inputStream,
        bool leaveOpen = false
    ) => Create(properties, inputStream, -1, -1, null, properties.Length < 5, leaveOpen);

    public static LzmaStream Create(
        byte[] properties,
        Stream inputStream,
        long inputSize,
        bool leaveOpen = false
    ) => Create(properties, inputStream, inputSize, -1, null, properties.Length < 5, leaveOpen);

    public static LzmaStream Create(
        byte[] properties,
        Stream inputStream,
        long inputSize,
        long outputSize,
        bool leaveOpen = false
    ) =>
        Create(
            properties,
            inputStream,
            inputSize,
            outputSize,
            null,
            properties.Length < 5,
            leaveOpen
        );

    public static LzmaStream Create(
        byte[] properties,
        Stream inputStream,
        long inputSize,
        long outputSize,
        Stream? presetDictionary,
        bool isLzma2,
        bool leaveOpen = false
    )
    {
        var lzma = new LzmaStream(
            properties,
            inputStream,
            inputSize,
            outputSize,
            isLzma2,
            leaveOpen
        );
        try
        {
            if (!isLzma2)
            {
                if (presetDictionary != null)
                {
                    lzma._outWindow.Train(presetDictionary);
                }

                lzma._rangeDecoder.Init(inputStream);
#if !LEGACY_DOTNET
                // Bound the fast buffered reader to the known compressed size (when available) so
                // it never reads past this entry's data even on unbounded/shared streams. When the
                // size is unknown (e.g. Zip data-descriptor entries), RangeCoder.Decoder falls back
                // to conservative per-byte reads on streams that cannot report a safe Length.
                lzma._rangeDecoder.SetFastLimit(lzma._rangeDecoderLimit);
#endif
            }
            else
            {
                if (presetDictionary != null)
                {
                    lzma._outWindow.Train(presetDictionary);
                    lzma._needDictReset = false;
                }
            }
            return lzma;
        }
        catch
        {
            lzma.ReleaseBuffers();
            throw;
        }
    }

    private LzmaStream(LzmaEncoderProperties properties, bool isLzma2, Stream outputStream)
    {
        _isLzma2 = isLzma2;
        _availableBytes = 0;
        _endReached = true;

        if (isLzma2)
        {
            _lzma2Encoder = new Lzma2EncoderStream(outputStream, properties);
            Properties = _lzma2Encoder.Properties;
            return;
        }

        _encoder = new Encoder();
        _encoder.SetCoderProperties(properties.PropIDs, properties.Properties);
        var prop = new byte[5];
        _encoder.WriteCoderProperties(prop);
        Properties = prop;
    }

    public static LzmaStream Create(
        LzmaEncoderProperties properties,
        bool isLzma2,
        Stream outputStream
    ) => Create(properties, isLzma2, null, outputStream);

    public static LzmaStream Create(
        LzmaEncoderProperties properties,
        bool isLzma2,
        Stream? presetDictionary,
        Stream outputStream
    )
    {
        if (isLzma2 && presetDictionary is not null)
        {
            // LZMA2 starts with a dictionary reset, so an external dictionary cannot be used.
            throw new InvalidParamException();
        }
        var lzma = new LzmaStream(properties, isLzma2, outputStream);
        if (isLzma2)
        {
            return lzma;
        }
        try
        {
            lzma._encoder!.SetStreams(null, outputStream, -1, -1);

            if (presetDictionary != null)
            {
                lzma._encoder.Train(presetDictionary);
            }
            return lzma;
        }
        catch
        {
            lzma.ReleaseBuffers();
            throw;
        }
    }

    public override bool CanRead => !_isDisposed && _encoder is null && _lzma2Encoder is null;

    public override bool CanSeek => false;

    public override bool CanWrite =>
        !_isDisposed && (_encoder is not null || _lzma2Encoder is not null);

    public override void Flush() { }

    Stream IStreamStack.BaseStream() => _inputStream!;

    protected override void Dispose(bool disposing)
    {
        if (_isDisposed)
        {
            return;
        }
        _isDisposed = true;
        try
        {
            if (disposing)
            {
                _lzma2Encoder?.Dispose();
            }
            if (disposing && _encoder != null)
            {
                _position = _encoder.Code(null, true);
            }
        }
        finally
        {
            if (disposing)
            {
                try
                {
                    ReleaseBuffers();
                }
                finally
                {
                    if (!_leaveOpen)
                    {
                        _inputStream?.Dispose();
                    }
                }
            }
            base.Dispose(disposing);
        }
    }

    private void ReleaseBuffers()
    {
        try
        {
            try
            {
                _encoder?.Dispose();
            }
            finally
            {
                _decoder?.Dispose();
            }
        }
        finally
        {
            try
            {
                _outWindow.Dispose();
            }
            finally
            {
                // Partial reads and failed decodes may not reach the normal
                // end-of-chunk path that returns the range decoder's fast buffer.
                _rangeDecoder.ReleaseStream();
                ReturnAsyncHeaderBuffer();
            }
        }
    }

    private void ThrowIfDisposed()
    {
        if (_isDisposed)
        {
            throw new ObjectDisposedException(nameof(LzmaStream));
        }
    }

    private byte[] GetAsyncHeaderBuffer() => _asyncHeaderBuffer ??= ArrayPool<byte>.Shared.Rent(6);

    private void ReturnAsyncHeaderBuffer()
    {
        if (_asyncHeaderBuffer is null)
        {
            return;
        }

        ArrayPool<byte>.Shared.Return(_asyncHeaderBuffer);
        _asyncHeaderBuffer = null;
    }

    public override long Length => _position + _availableBytes;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ThrowIfDisposed();
        decodeFailure?.Throw();
        if (count > 0)
        {
            EnsureReadMode(ReadMode.Synchronous);
        }

        try
        {
            if (_endReached)
            {
                return 0;
            }

            var total = 0;
            while (total < count)
            {
                if (_availableBytes == 0)
                {
                    if (_isLzma2)
                    {
                        DecodeChunkHeader();
                    }
                    else
                    {
                        _endReached = true;
                    }
                    if (_endReached)
                    {
                        break;
                    }
                }

                if (_availableBytes < 0)
                {
                    throw new DataErrorException();
                }

                var toProcess = count - total;
                if (toProcess > _availableBytes)
                {
                    toProcess = (int)_availableBytes;
                }

                _outWindow.SetLimit(toProcess);
                if (_uncompressedChunk)
                {
                    _inputPosition += _outWindow.CopyStream(_inputStream, toProcess);
                }
                else if (_decoder!.Code(_dictionarySize, _outWindow, _rangeDecoder))
                {
                    HandleEndMarker();
                }

                var read = _outWindow.Read(buffer, offset, toProcess);
                // Unknown-size raw LZMA can end without output; otherwise no progress is corruption.
                if (read == 0 && _availableBytes > 0)
                {
                    throw new DataErrorException();
                }
                total += read;
                offset += read;
                _position += read;
                _availableBytes -= read;

                if (_availableBytes == 0 && !_uncompressedChunk)
                {
                    if (_isLzma2 && _decoder!.HasEndMarker)
                    {
                        throw new DataErrorException();
                    }

                    // Check range corruption scenario
                    if (
                        !_rangeDecoder.IsFinished
                        || (_rangeDecoderLimit >= 0 && _rangeDecoder._total != _rangeDecoderLimit)
                    )
                    {
                        // Stream might have End Of Stream marker
                        _outWindow.SetLimit(1);
                        if (!_decoder!.Code(_dictionarySize, _outWindow, _rangeDecoder) || _isLzma2)
                        {
                            _rangeDecoder.ReleaseStream();
                            throw new DataErrorException();
                        }
                    }

                    _rangeDecoder.ReleaseStream();

                    _inputPosition += _rangeDecoder._total;
                    if (_outWindow.HasPending)
                    {
                        throw new DataErrorException();
                    }
                }
            }

            if (_endReached)
            {
                if (_inputSize >= 0 && _inputPosition != _inputSize)
                {
                    throw new DataErrorException();
                }
                if (_outputSize >= 0 && _position != _outputSize)
                {
                    throw new DataErrorException();
                }
            }

            return total;
        }
        catch (Exception exception)
        {
            // Decoder state may have advanced before the failure; never resume it.
            decodeFailure = ExceptionDispatchInfo.Capture(exception);
            throw;
        }
    }

    public override int ReadByte()
    {
        ThrowIfDisposed();
        var buffer = GetAsyncHeaderBuffer();
        return Read(buffer, 0, 1) == 0 ? -1 : buffer[0];
    }

    private void EnsureReadMode(ReadMode readMode)
    {
        if (_readMode == ReadMode.None)
        {
            _readMode = readMode;
            return;
        }

        if (_readMode != readMode)
        {
            throw new InvalidOperationException(
                "A LzmaStream cannot mix synchronous and asynchronous reads."
            );
        }
    }

    private int ReadChunkHeaderByte()
    {
        var value = _inputStream!.ReadByte();
        // EOF is not an LZMA2 end marker and must never enter chunk-size arithmetic.
        if (value < 0)
        {
            throw new DataErrorException();
        }
        _inputPosition++;
        return value;
    }

    private void SetChunkProperties(byte properties)
    {
        // A properties byte encodes (pb * 5 + lp) * 9 + lc with pb <= 4; a larger value is
        // corrupt stream data, not an invalid caller argument.
        if (properties >= 9 * 5 * 5 || properties % 9 + properties / 9 % 5 > 4)
        {
            throw new DataErrorException();
        }
        Properties[0] = properties;

        // Properties initialization resets every probability and match-state field.
        _decoder ??= new Decoder();
        _decoder.SetDecoderProperties(Properties);
    }

    private void DecodeChunkHeader()
    {
        var control = ReadChunkHeaderByte();

        if (control == 0x00)
        {
            if (_isLzma2 && _decoder is { HasEndMarker: true })
            {
                throw new DataErrorException();
            }

            _endReached = true;
            return;
        }

        if (control >= 0xE0 || control == 0x01)
        {
            _needProps = true;
            _needDictReset = false;
            _outWindow.Reset();
        }
        else if (_needDictReset)
        {
            throw new DataErrorException();
        }

        if (control >= 0x80)
        {
            _uncompressedChunk = false;

            _availableBytes = (control & 0x1F) << 16;
            _availableBytes += (ReadChunkHeaderByte() << 8) + ReadChunkHeaderByte() + 1;

            _rangeDecoderLimit = (ReadChunkHeaderByte() << 8) + ReadChunkHeaderByte() + 1;

            if (control >= 0xC0)
            {
                _needProps = false;
                SetChunkProperties((byte)ReadChunkHeaderByte());
            }
            else if (_needProps)
            {
                throw new DataErrorException();
            }
            else if (control >= 0xA0)
            {
                _decoder ??= new Decoder();
                _decoder.SetDecoderProperties(Properties);
            }

            if (_rangeDecoderLimit < 5)
            {
                throw new DataErrorException();
            }
            _rangeDecoder.Init(_inputStream);
#if !LEGACY_DOTNET
            // LZMA2 chunks share one underlying stream with the raw chunk-header bytes read
            // above/below, so the buffered fast-read path (see RangeCoder.Decoder's fast
            // buffer) must never physically read past this chunk's compressed size, or it
            // would desynchronize the stream position for the next chunk header.
            _rangeDecoder.SetFastLimit(_rangeDecoderLimit);
#endif
        }
        else if (control > 0x02)
        {
            throw new DataErrorException();
        }
        else
        {
            _uncompressedChunk = true;
            _availableBytes = (ReadChunkHeaderByte() << 8) + ReadChunkHeaderByte() + 1;
        }
    }

    private void HandleEndMarker()
    {
        if (_isLzma2)
        {
            throw new DataErrorException();
        }

        if (_outputSize >= 0 && _availableBytes != _outWindow.AvailableBytes)
        {
            throw new DataErrorException();
        }
        if (_outputSize < 0)
        {
            _availableBytes = _outWindow.AvailableBytes;
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        ThrowIfDisposed();
        if (_lzma2Encoder is not null)
        {
            _lzma2Encoder.Write(buffer, offset, count);
            _position += count;
            return;
        }
        if (_encoder != null)
        {
            _position = _encoder.Code(new MemoryStream(buffer, offset, count), false);
        }
    }

    public byte[] Properties { get; } = new byte[5];

    internal long CompressedBytesRead => _inputPosition;
}
