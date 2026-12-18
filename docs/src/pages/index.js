import {useState} from 'react';
import Link from '@docusaurus/Link';
import Layout from '@theme/Layout';
import Heading from '@theme/Heading';
import CodeBlock from '@theme/CodeBlock';

import styles from './index.module.css';

const producerCode = `using Dekaf;

await using var producer = await Kafka
    .CreateProducer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .BuildAsync();

await producer.ProduceAsync(
    "greetings", "hello", "Hello, Kafka!");`;

const consumerCode = `using Dekaf;

await using var consumer = await Kafka
    .CreateConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("greeting-reader")
    .SubscribeTo("greetings")
    .BuildAsync();

await foreach (var message in consumer.ConsumeAsync())
{
    Console.WriteLine(message.Value);
}`;

// The curves converge at each end. Use the same path for the printed
// lines and the message so the two stay aligned at every viewport size.
function strand(index) {
  const t = index / 32;
  return `M10 110
    C140 110 ${145 + 90 * t} ${-115 + 440 * t} ${295 + 90 * t} 110
    S${495 + 95 * t} ${250 - 280 * t} ${655 + 80 * t} 110
    S890 110 990 110`;
}

const strands = Array.from({length: 33}, (_, index) => strand(index));

function MessageStream() {
  const [sending, setSending] = useState(false);
  const [count, setCount] = useState(0);

  function receive() {
    setSending(false);
    setCount(value => value + 1);
  }

  function send() {
    if (window.matchMedia('(prefers-reduced-motion: reduce)').matches) {
      receive();
    } else {
      setSending(true);
    }
  }

  return (
    <section className={styles.stream} aria-label="Simulated message delivery">
      <svg viewBox="0 -50 1000 320" preserveAspectRatio="none" aria-hidden="true">
        <g stroke="currentColor" fill="none">
          {strands.map(path => <path key={path} d={path} vectorEffect="non-scaling-stroke" />)}
        </g>
        <g fill="currentColor">
          <circle cx="10" cy="110" r="7" />
          <circle cx="990" cy="110" r="7" />
        </g>
        {sending && (
          <path className={styles.pulse} d={strands[count % 2 ? 28 : 4]} pathLength="1000"
            onAnimationEnd={receive} />
        )}
      </svg>
      <div className={styles.controls}>
        <button type="button" onClick={send} disabled={sending}>
          <span aria-hidden="true">▶</span> Send message
        </button>
        <span className={styles.topic}>Demo · greetings</span>
        <span role="status">
          {sending ? 'Sending…' : count ? `Received: Hello, Kafka! · offset ${count - 1}` : 'Consumer waiting'}
        </span>
      </div>
    </section>
  );
}

const install = 'dotnet add package Dekaf';

function Install() {
  const [status, setStatus] = useState('');

  async function copy() {
    try {
      await navigator.clipboard.writeText(install);
      setStatus('Copied!');
    } catch {
      setStatus('Select the command to copy it manually');
    }
  }

  return (
    <div className={styles.install}>
      <code>{install}</code>
      <button type="button" onClick={copy} title="Copy install command" aria-label="Copy install command"
        onBlur={() => setStatus('')} onMouseLeave={() => setStatus('')}>
        Copy
      </button>
      <span className={styles.status} role="status">{status}</span>
    </div>
  );
}

const guides = [
  ['Producers', 'Batching, acknowledgements and transactions', '/docs/producer/basics'],
  ['Consumers', 'Consumer groups, partitions and offsets', '/docs/consumer/basics'],
  ['Hosting', 'Run a consumer as a .NET background service', '/docs/hosted-services'],
  ['Performance', 'Tune throughput, latency and memory use', '/docs/performance'],
];

function Example() {
  const [producer, setProducer] = useState(true);

  return (
    <section className={styles.row}>
      <Heading as="h2">Example</Heading>
      <div>
        <div className={styles.files}>
          <button type="button" aria-pressed={producer} onClick={() => setProducer(true)}>Producer.cs</button>
          <button type="button" aria-pressed={!producer} onClick={() => setProducer(false)}>Consumer.cs</button>
        </div>
        <CodeBlock language="csharp">{producer ? producerCode : consumerCode}</CodeBlock>
      </div>
    </section>
  );
}

export default function Home() {
  return (
    <Layout title="Apache Kafka for .NET" description="Dekaf is a high-performance Apache Kafka client written in pure C# for .NET.">
      <main className={styles.home}>
        <header className={styles.intro}>
          <Heading as="h1">Dekaf</Heading>
          <div>
            <p>A high-performance Apache Kafka client for .NET, written in pure C#.</p>
            <Link to="/docs/getting-started">Get started <span aria-hidden="true">→</span></Link>
          </div>
        </header>
        <MessageStream />
        <section className={styles.row}>
          <Heading as="h2">Install</Heading>
          <Install />
        </section>
        <Example />
        <section className={styles.row}>
          <Heading as="h2">Guides</Heading>
          <div className={styles.guides}>
            {guides.map(([title, description, to]) => (
              <Link key={title} to={to}>
                <strong>{title}</strong>
                <span>{description}</span>
                <span aria-hidden="true">→</span>
              </Link>
            ))}
          </div>
        </section>
      </main>
    </Layout>
  );
}
